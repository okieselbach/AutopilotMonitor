using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    // Declaration order == wire order.

    /// <summary>
    /// Body of POST global/sessions/{sessionId}/copy. One shape for the dry run and the copy: a call without
    /// <see cref="PlanToken"/> writes nothing and answers with the plan; the same body plus the token of a clean plan
    /// writes the copy.
    /// </summary>
    public class SessionCopyRequest : IApiRequest
    {
        /// <summary>The tenant that receives the copy.</summary>
        public string? TargetTenantId { get; set; }
        /// <summary>The tenant of the source session, for a session the lookup table does not know.</summary>
        public string? SourceTenantId { get; set; }
        /// <summary>Replacements added to the suggested ones or overriding them; a <c>to</c> equal to <c>from</c> keeps the value.</summary>
        public List<SessionCopyReplacement>? Replacements { get; set; }
        /// <summary>Replace identities (people, device, domains, addresses). Always on across tenants, off by default within one.</summary>
        public bool? Scrub { get; set; }
        /// <summary>Names for people (first.last) in place of the built-in pool.</summary>
        public List<string>? NamePool { get; set; }
        /// <summary>Move the whole session by whole days (negative = earlier); not together with <see cref="StartDate"/>.</summary>
        public int? TimeShiftDays { get; set; }
        /// <summary>yyyy-MM-dd: move the session by whole days so it starts on this UTC day.</summary>
        public string? StartDate { get; set; }
        /// <summary>Accept a time shift that puts the end of the session after now.</summary>
        public bool? AllowFuture { get; set; }
        /// <summary>Replaces the location of the session and of its device_location event.</summary>
        public SessionCopyGeo? Geo { get; set; }
        /// <summary>Demo story, written as the operator note of the copy.</summary>
        public string? Note { get; set; }
        /// <summary>The token of a clean dry run with the same body; only with it is anything written.</summary>
        public string? PlanToken { get; set; }
    }

    /// <summary>One replacement: <see cref="From"/> becomes <see cref="To"/> in every value and key, ignoring case; a <see cref="From"/> of only letters and digits only as a whole word.</summary>
    public class SessionCopyReplacement
    {
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        /// <summary>Answers only: why the value is replaced (<see cref="SessionCopyReplacementKinds"/>).</summary>
        public string? Kind { get; set; }
    }

    /// <summary>The location a copy shows in place of the source's.</summary>
    public class SessionCopyGeo
    {
        public string City { get; set; } = string.Empty;
        public string Region { get; set; } = string.Empty;
        /// <summary>Two-letter country code.</summary>
        public string Country { get; set; } = string.Empty;
        public double Latitude { get; set; }
        public double Longitude { get; set; }
    }

    /// <summary>Answer of POST global/sessions/{sessionId}/copy, for the dry run and the copy.</summary>
    public class SessionCopyResponse : IApiResponse
    {
        /// <summary><see cref="SessionCopyOutcomes"/>: planned, blocked, copied or alreadyCopied.</summary>
        public string Outcome { get; set; } = string.Empty;
        /// <summary>What happened and what to do next.</summary>
        public string Message { get; set; } = string.Empty;
        /// <summary>Planned only: send it with the same body to write the copy.</summary>
        public string? PlanToken { get; set; }
        public string NewSessionId { get; set; } = string.Empty;
        public string SourceTenantId { get; set; } = string.Empty;
        public string SourceSessionId { get; set; } = string.Empty;
        public string TargetTenantId { get; set; } = string.Empty;
        /// <summary>The domain name of the target tenant, the name it is known by.</summary>
        public string? TargetDomain { get; set; }
        public bool Scrub { get; set; }
        public int TimeShiftDays { get; set; }
        /// <summary>The time columns of the session row before and after the shift.</summary>
        public List<SessionCopyTimeChange>? TimeChanges { get; set; }
        /// <summary>Rows the copy writes (or wrote) per table.</summary>
        public Dictionary<string, int>? RowsByTable { get; set; }
        /// <summary>Software inventory counters of the target the copy adds one to.</summary>
        public int InventoryCounters { get; set; }
        /// <summary>Every replacement, longest first.</summary>
        public List<SessionCopyReplacement>? Replacements { get; set; }
        /// <summary>Identities found without a replacement; each needs one in <c>replacements</c> before a copy.</summary>
        public List<SessionCopyFinding>? Unresolved { get; set; }
        /// <summary>Places where a source value would remain after the replacements.</summary>
        public List<SessionCopyLeak>? Leaks { get; set; }
        /// <summary>Other reasons the plan cannot be written.</summary>
        public List<string>? Blockers { get; set; }
        /// <summary>Free text that stays as it is, for review.</summary>
        public SessionCopyFreeStrings? FreeStrings { get; set; }
        /// <summary>The session row as the copy writes it (values cut to 120 characters).</summary>
        public Dictionary<string, string>? SessionRow { get; set; }
        /// <summary>Copied only: the read-back of the new session.</summary>
        public SessionCopyVerification? Verification { get; set; }
        /// <summary>Entries left out of the lists above to keep the answer small, by list.</summary>
        public Dictionary<string, int>? Omitted { get; set; }
        public long DurationMs { get; set; }
    }

    /// <summary>One time column of the session row, before and after the shift (ISO 8601, UTC).</summary>
    public class SessionCopyTimeChange
    {
        public string Column { get; set; } = string.Empty;
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
    }

    /// <summary>An identity the copy found but has no replacement for.</summary>
    public class SessionCopyFinding
    {
        /// <summary><see cref="SessionCopyReplacementKinds"/>.</summary>
        public string Kind { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    /// <summary>A source value that would remain in the copy.</summary>
    public class SessionCopyLeak
    {
        public string Table { get; set; } = string.Empty;
        public string PartitionKey { get; set; } = string.Empty;
        public string RowKey { get; set; } = string.Empty;
        public string Column { get; set; } = string.Empty;
        /// <summary>The source value found.</summary>
        public string Value { get; set; } = string.Empty;
        /// <summary>The text around it.</summary>
        public string Context { get; set; } = string.Empty;
    }

    /// <summary>Free text of the copy that no replacement touched, as it would be written.</summary>
    public class SessionCopyFreeStrings
    {
        public List<string> EventSources { get; set; } = new List<string>();
        public List<string> AppNames { get; set; } = new List<string>();
        /// <summary>The software inventory names the copy adds to the target tenant.</summary>
        public List<string> SoftwareNames { get; set; } = new List<string>();
        public string? FailureReason { get; set; }
        /// <summary>The first message per event type.</summary>
        public Dictionary<string, string> SampleMessages { get; set; } = new Dictionary<string, string>();
        /// <summary>The notes of the source session ("lane: note"); they are not copied.</summary>
        public List<string> SourceNotes { get; set; } = new List<string>();
    }

    /// <summary>The read-back of a written copy.</summary>
    public class SessionCopyVerification
    {
        public bool Ok { get; set; }
        /// <summary>Rows found under the new session id per table, as the deletion of the session would find them.</summary>
        public Dictionary<string, int> RowsByTable { get; set; } = new Dictionary<string, int>();
        public List<string> Problems { get; set; } = new List<string>();
    }

    /// <summary>Values of <see cref="SessionCopyResponse.Outcome"/>.</summary>
    public static class SessionCopyOutcomes
    {
        /// <summary>Dry run of a clean plan: the answer carries the plan token.</summary>
        public const string Planned = "planned";
        /// <summary>Dry run of a plan that cannot be written yet: unresolved identities, leaks or blockers.</summary>
        public const string Blocked = "blocked";
        public const string Copied = "copied";
        /// <summary>A copy with this plan token exists already.</summary>
        public const string AlreadyCopied = "alreadyCopied";
    }

    /// <summary>Values of <see cref="SessionCopyReplacement.Kind"/> and <see cref="SessionCopyFinding.Kind"/>.</summary>
    public static class SessionCopyReplacementKinds
    {
        public const string Tenant = "tenant";
        public const string Session = "session";
        public const string Upn = "upn";
        public const string Person = "person";
        public const string NetBios = "netbios";
        public const string Domain = "domain";
        public const string Device = "device";
        public const string DeviceNameTemplate = "deviceNameTemplate";
        public const string Serial = "serial";
        public const string Thumbprint = "thumbprint";
        public const string Mac = "mac";
        public const string Ip = "ip";
        /// <summary>The device's Entra, Intune or Autopilot id.</summary>
        public const string DeviceId = "deviceId";
        /// <summary>A name of the source tenant: its display name, or the company name it gave.</summary>
        public const string TenantName = "tenantName";
        public const string Manual = "manual";
    }
}
