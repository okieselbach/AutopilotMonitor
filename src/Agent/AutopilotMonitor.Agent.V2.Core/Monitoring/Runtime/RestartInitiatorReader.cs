using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Enrollment.SystemSignals;
using AutopilotMonitor.DecisionCore.Engine;

namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime
{
    /// <summary>The process that initiated a shutdown and the reason code it gave.</summary>
    internal sealed class RestartInitiator
    {
        public RestartInitiator(string process, string reasonCode = null)
        {
            Process = process;
            ReasonCode = reasonCode;
        }

        /// <summary>
        /// File name of the process, or <see cref="RestartInitiators.NoneLogged"/> /
        /// <see cref="RestartInitiators.Unknown"/>.
        /// </summary>
        public string Process { get; }

        /// <summary>Shutdown reason code as Windows logs it (<c>0x80020003</c>); null without a process.</summary>
        public string ReasonCode { get; }
    }

    /// <summary>
    /// Reads which process initiated the shutdown before the last boot: User32 event 1074 in the
    /// System log. Only the process file name and the reason code are taken; the device name, the
    /// account and the free-text comment of the event are never read out, and the reason text is
    /// left out because Windows localizes it.
    /// <para>
    /// Events are paired by record order, never by time: the clock is often stepped between two
    /// boots during OOBE, and then the times in the log run backwards while the order still holds.
    /// </para>
    /// </summary>
    internal static class RestartInitiatorReader
    {
        internal const int EventId_ShutdownInitiated = 1074;
        internal const int EventId_Boot = 6009;

        internal static readonly string XPath =
            $"*[System[(Provider[@Name='EventLog'] and EventID={EventId_Boot})" +
            $" or (Provider[@Name='User32'] and EventID={EventId_ShutdownInitiated})]]";

        // EventData positions of User32 1074: param1 = "<path> (<device>)", param4 = reason code.
        private const int ProcessProperty = 0;
        private const int ReasonCodeProperty = 3;

        internal readonly struct LogEntry
        {
            public LogEntry(int eventId, string process = null, string reasonCode = null)
            {
                EventId = eventId;
                Process = process;
                ReasonCode = reasonCode;
            }

            public int EventId { get; }
            public string Process { get; }
            public string ReasonCode { get; }
        }

        /// <summary>Never throws and never returns null.</summary>
        public static RestartInitiator ReadForLastBoot()
        {
            try
            {
                return FindForLastBoot(ReadNewestFirst());
            }
            catch
            {
                // Access denied, event log service down.
                return new RestartInitiator(RestartInitiators.Unknown);
            }
        }

        /// <summary>
        /// The newest 1074 between the last boot and the boot before it. "None logged" is claimed only
        /// when the earlier boot was reached; a log that ends before it proves nothing.
        /// </summary>
        internal static RestartInitiator FindForLastBoot(IEnumerable<LogEntry> newestFirst)
        {
            var lastBootSeen = false;
            foreach (var entry in newestFirst)
            {
                if (entry.EventId == EventId_Boot)
                {
                    if (lastBootSeen)
                        return new RestartInitiator(RestartInitiators.NoneLogged);
                    lastBootSeen = true;
                }
                // A 1074 newer than the last boot announces the next shutdown, not this restart.
                else if (lastBootSeen)
                {
                    var process = ProcessFileName(entry.Process);
                    return process == null
                        ? new RestartInitiator(RestartInitiators.Unknown)
                        : new RestartInitiator(process, entry.ReasonCode);
                }
            }
            return new RestartInitiator(RestartInitiators.Unknown);
        }

        /// <summary><c>C:\Windows\servicing\TrustedInstaller.exe (DEVICE)</c> → <c>TrustedInstaller.exe</c>.</summary>
        internal static string ProcessFileName(string loggedProcess)
        {
            var path = (loggedProcess ?? string.Empty).Trim();
            if (path.EndsWith(")", StringComparison.Ordinal))
            {
                var device = path.LastIndexOf(" (", StringComparison.Ordinal);
                if (device >= 0) path = path.Substring(0, device);
            }
            return SystemTimelineTracker.ProcessLeafName(path);
        }

        private static IEnumerable<LogEntry> ReadNewestFirst()
        {
            var query = new EventLogQuery("System", PathType.LogName, XPath) { ReverseDirection = true };
            using (var reader = new EventLogReader(query))
            {
                EventRecord record;
                while ((record = reader.ReadEvent()) != null)
                {
                    using (record)
                    {
                        yield return record.Id == EventId_ShutdownInitiated
                            ? new LogEntry(record.Id, Property(record, ProcessProperty), Property(record, ReasonCodeProperty))
                            : new LogEntry(record.Id);
                    }
                }
            }
        }

        private static string Property(EventRecord record, int index) =>
            record.Properties.Count > index
                ? Convert.ToString(record.Properties[index].Value, CultureInfo.InvariantCulture)
                : null;
    }
}
