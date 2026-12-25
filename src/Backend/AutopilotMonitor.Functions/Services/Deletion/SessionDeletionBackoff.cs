using System;
using Azure.Data.Tables;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// How long a session is left alone after its deletion snapshot could not be produced. A failed
    /// attempt may have read every row of the session, so neither the retention run nor a repeated
    /// delete request may start the next one at once. The wait doubles with every further failure.
    /// The failures are kept on the Sessions row (<see cref="Columns"/>).
    /// </summary>
    public sealed record SessionDeletionBackoff(TimeSpan First, TimeSpan Max)
    {
        /// <summary>Two retention runs apart at least: the run after a failure always skips the session.</summary>
        public static readonly SessionDeletionBackoff Retention = new(TimeSpan.FromHours(24), TimeSpan.FromDays(7));

        /// <summary>A person who asks again may try sooner than the retention run.</summary>
        public static readonly SessionDeletionBackoff Admin = new(TimeSpan.FromMinutes(10), TimeSpan.FromHours(24));

        /// <summary>Sessions-row columns that hold the failures; written with the release of the Preparing lock.</summary>
        public static class Columns
        {
            public const string FailureCount = "DeletionFailureCount";
            public const string LastFailedAt = "DeletionLastFailedAt";
            public const string LastFailure = "DeletionLastFailure";

            public static readonly string[] All = { FailureCount, LastFailedAt, LastFailure };
        }

        /// <summary>
        /// The wait that applies to <paramref name="actor"/>; null when none does. Offboarding a tenant
        /// has none: it runs once, on request, and bounds its own retries.
        /// </summary>
        public static SessionDeletionBackoff? For(DeletionActor actor) => actor.Type switch
        {
            "maintenance" => Retention,
            "admin" => Admin,
            _ => null,
        };

        /// <summary>When the next attempt may start; null when no attempt has failed.</summary>
        public DateTime? RetryAt(TableEntity sessionRow)
        {
            var failures = sessionRow.GetInt32(Columns.FailureCount) ?? 0;
            var lastFailedAt = sessionRow.GetDateTimeOffset(Columns.LastFailedAt);
            return failures > 0 && lastFailedAt != null ? RetryAt(failures, lastFailedAt.Value.UtcDateTime) : null;
        }

        public DateTime RetryAt(int failures, DateTime lastFailedAtUtc)
        {
            // The exponent is capped so the factor cannot overflow; Max is reached long before.
            var factor = 1L << Math.Clamp(failures - 1, 0, 20);
            return lastFailedAtUtc + TimeSpan.FromTicks(Math.Min(First.Ticks * factor, Max.Ticks));
        }

        /// <summary>Whether the session still waits at <paramref name="nowUtc"/>.</summary>
        public bool IsWaiting(TableEntity sessionRow, DateTime nowUtc) => RetryAt(sessionRow) > nowUtc;
    }
}
