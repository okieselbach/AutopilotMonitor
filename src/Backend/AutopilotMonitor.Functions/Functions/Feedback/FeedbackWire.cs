using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Functions.Feedback;

/// <summary>The one projection of a stored feedback entry onto the wire: the list and the triage answer share it.</summary>
internal static class FeedbackWire
{
    internal static FeedbackEntryWire ToWire(FeedbackEntry e) => new()
    {
        Type = e.Type,
        Upn = e.Upn,
        TenantId = e.TenantId,
        DisplayName = e.DisplayName,
        Rating = e.Rating,
        Comment = e.Comment,
        Dismissed = e.Dismissed,
        Submitted = e.Submitted,
        InteractedAt = e.InteractedAt?.ToString("o"),
        HistoryRowKey = e.HistoryRowKey,
        DomainName = e.DomainName,
        FeedbackId = e.FeedbackId,
        ContactEmail = e.ContactEmail,
        DismissCount = e.Type == FeedbackEntryType.InApp ? e.DismissCount : null,
        HandledAt = e.HandledAt?.ToString("o"),
        HandledBy = e.HandledBy,
        AdminNote = e.AdminNote,
    };
}
