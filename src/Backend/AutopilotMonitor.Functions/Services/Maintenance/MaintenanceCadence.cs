using System;

namespace AutopilotMonitor.Functions.Services.Maintenance
{
    /// <summary>
    /// When the 2-hour timer runs a maintenance task (D-460): once per period of <see cref="PeriodHours"/> hours counted
    /// from <see cref="AnchorHourUtc"/>, or never (<see cref="OnRequest"/>, run only when asked). A period of 2 hours is
    /// every run. A task is due when it has not succeeded since the start of the period the run falls in, so a failure
    /// is retried by the next run, a manual run inside a period settles it, and nothing a manual run does ever moves an
    /// anchor. Periods divide a day and start on even hours, the timer's ticks.
    /// </summary>
    public readonly struct MaintenanceCadence : IEquatable<MaintenanceCadence>
    {
        /// <summary>A timer that fires a little early still lands in the period it was meant for.</summary>
        public static readonly TimeSpan EarlyFireTolerance = TimeSpan.FromMinutes(5);

        /// <summary>The timer's own interval; a task with this period runs in every timer run.</summary>
        public const int TimerIntervalHours = 2;

        private MaintenanceCadence(int? periodHours, int anchorHourUtc)
        {
            PeriodHours = periodHours;
            AnchorHourUtc = anchorHourUtc;
        }

        /// <summary>Hours per period; null for a task the timer never runs.</summary>
        public int? PeriodHours { get; }

        /// <summary>The UTC hour periods are counted from.</summary>
        public int AnchorHourUtc { get; }

        public bool Scheduled => PeriodHours.HasValue;

        public static MaintenanceCadence EveryRun { get; } = new MaintenanceCadence(TimerIntervalHours, 0);

        public static MaintenanceCadence OnRequest { get; } = new MaintenanceCadence(null, 0);

        public static MaintenanceCadence Every(int hours, int anchorHourUtc) => new MaintenanceCadence(hours, anchorHourUtc);

        public static MaintenanceCadence Daily(int anchorHourUtc) => new MaintenanceCadence(24, anchorHourUtc);

        /// <summary>The start of the period <paramref name="at"/> falls in; null for <see cref="OnRequest"/>.</summary>
        public DateTimeOffset? PeriodStart(DateTimeOffset at)
        {
            if (PeriodHours is not int hours)
                return null;
            var anchor = TimeSpan.FromHours(AnchorHourUtc);
            var shifted = at.UtcDateTime + EarlyFireTolerance - anchor;
            var period = TimeSpan.FromHours(hours).Ticks;
            // Ticks count from midnight of day one, and every period divides a day: flooring them lands on the anchors.
            var start = new DateTime(shifted.Ticks - shifted.Ticks % period, DateTimeKind.Utc) + anchor;
            return new DateTimeOffset(start);
        }

        /// <summary>Whether a run starting at <paramref name="runStart"/> runs the task, given the period it last settled.</summary>
        public bool IsDue(DateTimeOffset? settledPeriodStart, DateTimeOffset runStart)
            => PeriodStart(runStart) is { } current && (settledPeriodStart is not { } settled || settled < current);

        /// <summary>
        /// When the timer runs the task next, seen at <paramref name="now"/>: the next timer tick while it is due, else the
        /// start of the next period. Null for <see cref="OnRequest"/>.
        /// </summary>
        public DateTimeOffset? NextDue(DateTimeOffset? settledPeriodStart, DateTimeOffset now)
        {
            if (PeriodStart(now) is not { } current)
                return null;
            return IsDue(settledPeriodStart, now)
                ? NextTimerTick(now)
                : current + TimeSpan.FromHours(PeriodHours!.Value);
        }

        /// <summary>The first even UTC hour after <paramref name="now"/>.</summary>
        public static DateTimeOffset NextTimerTick(DateTimeOffset now)
        {
            var interval = TimeSpan.FromHours(TimerIntervalHours).Ticks;
            var ticks = now.UtcDateTime.Ticks;
            return new DateTimeOffset(new DateTime(ticks - ticks % interval + interval, DateTimeKind.Utc));
        }

        public bool Equals(MaintenanceCadence other) => PeriodHours == other.PeriodHours && AnchorHourUtc == other.AnchorHourUtc;

        public override bool Equals(object? obj) => obj is MaintenanceCadence other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(PeriodHours, AnchorHourUtc);

        public override string ToString() => PeriodHours switch
        {
            null => "on request",
            TimerIntervalHours => "every run",
            24 => $"daily at {AnchorHourUtc:00}:00 UTC",
            _ => $"every {PeriodHours} h from {AnchorHourUtc:00}:00 UTC",
        };
    }
}
