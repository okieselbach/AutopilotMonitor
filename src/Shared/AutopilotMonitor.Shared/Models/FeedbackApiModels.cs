using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    // Declaration order == wire order.

    /// <summary>Response of GET feedback/eligibility: whether the caller should be shown the feedback prompt.</summary>
    public class FeedbackEligibilityResponse : IApiResponse
    {
        public bool Eligible { get; set; }
    }

    /// <summary>Response of GET feedback/all (Global Admin dashboard): every stored feedback entry.</summary>
    public class FeedbackListResponse : IApiResponse
    {
        public IReadOnlyList<FeedbackEntryWire> Feedback { get; set; } = default!;
    }

    /// <summary>One feedback interaction as rendered on the Global Admin dashboard.</summary>
    public class FeedbackEntryWire
    {
        public string? Type { get; set; }
        public string? Upn { get; set; }
        public string? TenantId { get; set; }
        public string? DisplayName { get; set; }
        /// <summary>Absent on dismissals.</summary>
        public int? Rating { get; set; }
        /// <summary>Absent on dismissals.</summary>
        public string? Comment { get; set; }
        public bool Dismissed { get; set; }
        public bool Submitted { get; set; }
        /// <summary>ISO-8601 round-trip string; absent when never stamped.</summary>
        public string? InteractedAt { get; set; }
        public string? HistoryRowKey { get; set; }
        public string? DomainName { get; set; }
        /// <summary>The entry's 12-character reference (lowercase hex) on every kind; absent only on a row that has none yet.</summary>
        public string? FeedbackId { get; set; }
        /// <summary>Reply address a general-feedback sender entered; absent when none was given.</summary>
        public string? ContactEmail { get; set; }
        /// <summary>How often a rating prompt was dismissed (0 to 2); absent on the other kinds.</summary>
        public int? DismissCount { get; set; }
        /// <summary>When an operator marked the entry Done (ISO-8601 round-trip string); absent while it is open.</summary>
        public string? HandledAt { get; set; }
        /// <summary>Sign-in name of the operator who marked the entry Done; absent while it is open.</summary>
        public string? HandledBy { get; set; }
        /// <summary>The operator's internal note on the entry; absent when there is none.</summary>
        public string? AdminNote { get; set; }
    }

    /// <summary>Body of POST feedback.</summary>
    public class FeedbackRequest : IApiRequest
    {
        /// <summary>1..5 for a submission; omitted on a dismissal.</summary>
        public int? Rating { get; set; }
        public string? Comment { get; set; }
        public bool Dismissed { get; set; }
    }

    /// <summary>Body of POST feedback/general: free-text feedback from a member of a tenant to the Autopilot Monitor team.</summary>
    public class GeneralFeedbackRequest : IApiRequest
    {
        /// <summary>The feedback text, 1 to 4096 characters after trimming.</summary>
        public string Message { get; set; } = default!;
        /// <summary>Optional reply address, for senders whose sign-in name is not a mailbox.</summary>
        public string? ContactEmail { get; set; }
    }

    /// <summary>Body of PATCH global/feedback/{feedbackId}: the operator's triage of one entry. At least one field is set.</summary>
    public class UpdateFeedbackTriageRequest : IApiRequest
    {
        /// <summary>True marks the entry Done (an entry already Done keeps its first stamp), false reopens it; omitted = unchanged.</summary>
        public bool? Handled { get; set; }
        /// <summary>The new internal note, trimmed, at most 4096 characters; empty removes it; omitted = unchanged.</summary>
        public string? AdminNote { get; set; }
    }

    /// <summary>Success body of PATCH global/feedback/{feedbackId}: the entry as stored afterwards.</summary>
    // Declaration order == wire order.
    public class UpdateFeedbackTriageResponse : IApiResponse
    {
        public bool Success { get; set; }
        public FeedbackEntryWire Feedback { get; set; } = default!;
    }
}
