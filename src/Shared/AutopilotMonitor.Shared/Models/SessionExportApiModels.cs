using System;

namespace AutopilotMonitor.Shared.Models
{
    // Declaration order == wire order.

    /// <summary>
    /// Response of POST global/sessions/{sessionId}/export-ticket: a short-lived, self-authenticating download URL for
    /// every stored row of one session of the caller's own tenant (HMAC ticket in the query string).
    /// </summary>
    public class SessionExportTicketResponse : IApiResponse
    {
        public bool Success { get; set; }

        /// <summary>Relative download URL ("/api/global/session-exports/download?t=...").</summary>
        public string Url { get; set; } = default!;

        public DateTime ExpiresAt { get; set; }
        public string TenantId { get; set; } = default!;
        public string SessionId { get; set; } = default!;

        /// <summary>Name of the gzip-compressed JSON file the URL returns.</summary>
        public string FileName { get; set; } = default!;
    }
}
