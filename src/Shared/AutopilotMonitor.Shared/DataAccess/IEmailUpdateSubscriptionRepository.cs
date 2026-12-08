using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Repository for e-mail updates (table <c>EmailUpdateSubscriptions</c>): one subscription row per
    /// person (PK = home tenant, RK = oid) and one lookup row per live confirmation code and unsubscribe
    /// token, which the anonymous routes find by hash. Every row binds a credential; the implementation
    /// propagates storage exceptions, callers decide what is fail-soft.
    /// </summary>
    public interface IEmailUpdateSubscriptionRepository
    {
        // --- Subscriptions (PK = home tenant, RK = oid) ---
        Task<EmailUpdateSubscription?> GetAsync(string tenantId, string objectId);
        /// <summary>Insert only; false when the row exists already (a concurrent creator).</summary>
        Task<bool> TryAddAsync(EmailUpdateSubscription subscription);
        /// <summary>Whole-row replace on the ETag the row was read with; false when it changed or vanished underneath.</summary>
        Task<bool> TryReplaceAsync(EmailUpdateSubscription subscription);
        /// <summary>Delete on the ETag the row was read with; false when it changed or vanished underneath.</summary>
        Task<bool> TryDeleteAsync(EmailUpdateSubscription subscription);

        // --- Lookup rows (PK = kind, RK = SHA-256 of the secret) ---
        Task<EmailUpdateLookup?> GetLookupAsync(EmailUpdateLookupKind kind, string secretHash);
        /// <summary>Upsert: the hash of a fresh random secret never collides, and a retried write stays harmless.</summary>
        Task PutLookupAsync(EmailUpdateLookup lookup);
        /// <summary>Delete; a row that is already gone is not an error.</summary>
        Task DeleteLookupAsync(EmailUpdateLookupKind kind, string secretHash);

        // --- Maintenance (cross-partition scans; never on a request path) ---
        Task<List<EmailUpdateSubscription>> GetAllAsync();
        Task<List<EmailUpdateLookup>> GetAllLookupsAsync();
    }

    /// <summary>The two secrets an e-mail carries, each found through its own lookup row.</summary>
    public enum EmailUpdateLookupKind
    {
        /// <summary>The one-shot confirmation code of a pending subscription.</summary>
        Confirm,
        /// <summary>The unsubscribe token of a subscription, stable for the row's lifetime.</summary>
        Unsubscribe,
    }

    /// <summary>
    /// One person's subscription. Status <c>none</c> is the rest a subscription leaves while its
    /// confirmation-mail counter still runs: no address, no code, no token; it makes the limit
    /// survive a cancelled request.
    /// </summary>
    public class EmailUpdateSubscription
    {
        /// <summary>The person's HOME tenant (lowercase).</summary>
        public string TenantId { get; set; } = string.Empty;
        /// <summary>The person's Entra object id (lowercase).</summary>
        public string ObjectId { get; set; } = string.Empty;
        /// <summary>Constants.EmailUpdates.Status.</summary>
        public string Status { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public bool WhatsNew { get; set; }
        public bool Announcements { get; set; }
        /// <summary>Base64url(SHA-256(code)) of the pending confirmation; the code itself is never stored.</summary>
        public string? ConfirmCodeHash { get; set; }
        public DateTime? ConfirmExpiresUtc { get; set; }
        /// <summary>Confirmation mails sent since <see cref="ConfirmWindowStartUtc"/>.</summary>
        public int ConfirmMailsInWindow { get; set; }
        public DateTime? ConfirmWindowStartUtc { get; set; }
        /// <summary>When the current address was requested (consent evidence, with <see cref="ConfirmedUtc"/>).</summary>
        public DateTime? RequestedUtc { get; set; }
        public DateTime? ConfirmedUtc { get; set; }
        /// <summary>
        /// The plain unsubscribe token: every update mail carries it, so it is stored as is (the table is
        /// credential-bearing). Its lookup row is keyed by its hash.
        /// </summary>
        public string? UnsubscribeToken { get; set; }
        /// <summary>Storage concurrency token of the row as read.</summary>
        public string? ETag { get; set; }
    }

    /// <summary>Points from the hash of a code or token to the subscription it belongs to.</summary>
    public class EmailUpdateLookup
    {
        public EmailUpdateLookupKind Kind { get; set; }
        public string SecretHash { get; set; } = string.Empty;
        /// <summary>The subscription's tenant (lowercase); the offboarding wipe keys on it.</summary>
        public string TenantId { get; set; } = string.Empty;
        public string ObjectId { get; set; } = string.Empty;
        /// <summary>Lets the maintenance sweep tell an orphan from a row whose subscription is still being written.</summary>
        public DateTime CreatedUtc { get; set; }
    }
}
