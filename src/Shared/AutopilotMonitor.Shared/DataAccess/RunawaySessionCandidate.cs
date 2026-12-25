using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// A session that stores unusually many rows, as the maintenance scan finds it.
    /// <see cref="Session"/> carries only the columns that scan reads. The signal and transition
    /// counts are the ingest's own counters, which count a replayed upload twice.
    /// </summary>
    public sealed class RunawaySessionCandidate
    {
        public RunawaySessionCandidate(SessionSummary session, int signalCount, int transitionCount)
        {
            Session = session;
            SignalCount = signalCount;
            TransitionCount = transitionCount;
        }

        public SessionSummary Session { get; }
        public int SignalCount { get; }
        public int TransitionCount { get; }

        public void Deconstruct(out SessionSummary session, out int signalCount, out int transitionCount)
        {
            session = Session;
            signalCount = SignalCount;
            transitionCount = TransitionCount;
        }
    }
}
