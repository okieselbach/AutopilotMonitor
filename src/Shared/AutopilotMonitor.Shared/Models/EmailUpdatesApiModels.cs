using System;

namespace AutopilotMonitor.Shared.Models
{
    // E-mail updates (Functions/EmailUpdates, plan email-updates-subscription). Declaration order == wire order.

    /// <summary>
    /// GET · PUT · DELETE notifications/email-updates — the caller's own subscription to What's new and
    /// Service announcements by e-mail.
    /// </summary>
    public class EmailUpdatesStatusResponse : IApiResponse
    {
        /// <summary>none · pending (a confirmation link is out) · confirmed (updates go out).</summary>
        public string Status { get; set; } = default!;
        /// <summary>The address updates go to, or the one waiting for confirmation; absent with status none.</summary>
        public string? Email { get; set; }
        public bool WhatsNew { get; set; }
        public bool Announcements { get; set; }
        /// <summary>When the address was confirmed; present with status confirmed.</summary>
        public DateTime? ConfirmedUtc { get; set; }
    }

    /// <summary>
    /// PUT notifications/email-updates — subscribe, change topics or address, or send the confirmation
    /// again. A new address needs a new confirmation and stops updates to the old one; topics alone do not.
    /// </summary>
    public class EmailUpdatesSubscribeRequest : IApiRequest
    {
        public string Email { get; set; } = default!;
        public bool WhatsNew { get; set; }
        public bool Announcements { get; set; }
        /// <summary>Send a new confirmation link for the pending address; the previous link stops working.</summary>
        public bool Resend { get; set; }
    }

    /// <summary>POST notifications/email-updates/confirm — the code from the confirmation link (anonymous).</summary>
    public class EmailUpdatesConfirmRequest : IApiRequest
    {
        public string Code { get; set; } = default!;
    }

    /// <summary>POST notifications/email-updates/confirm — what the confirmed subscription delivers, and where.</summary>
    public class EmailUpdatesConfirmResponse : IApiResponse
    {
        public string Email { get; set; } = default!;
        public bool WhatsNew { get; set; }
        public bool Announcements { get; set; }
    }

    /// <summary>POST notifications/email-updates/unsubscribe — the address that gets no more update e-mails.</summary>
    public class EmailUpdatesUnsubscribeResponse : IApiResponse
    {
        public string Email { get; set; } = default!;
    }
}
