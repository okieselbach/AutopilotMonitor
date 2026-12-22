using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// The secret fields of <see cref="TenantConfiguration"/> and <see cref="AdminConfiguration"/>: the one
    /// list behind the audit diff and the raw table surface. The two <c>RedactedCopyForReader</c> methods
    /// name their fields themselves; <c>ConfigRedactionTests</c> holds them and this list together, so a
    /// new secret field is hidden on every surface or fails the build.
    /// </summary>
    public static class ConfigSecretFields
    {
        /// <summary>Fields whose whole value is the secret.</summary>
        public static readonly IReadOnlyCollection<string> Values = new[]
        {
            nameof(TenantConfiguration.DiagnosticsBlobSasUrl),
            nameof(TenantConfiguration.WebhookUrl),
            nameof(TenantConfiguration.WebhookCustomHeadersJson),
            nameof(AdminConfiguration.PlatformStatsBlobSasUrl),
            nameof(AdminConfiguration.NvdApiKey),
        };

        /// <summary>
        /// Notification channel lists: the list itself may be read (ids, names, toggles), the destination,
        /// headers and signing secret of each channel may not.
        /// </summary>
        public static readonly IReadOnlyCollection<string> ChannelLists = new[]
        {
            nameof(TenantConfiguration.NotificationChannelsJson),
            nameof(AdminConfiguration.OpsNotificationChannelsJson),
        };

        private static readonly HashSet<string> ValueSet = new(Values, StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ChannelListSet = new(ChannelLists, StringComparer.OrdinalIgnoreCase);

        public static bool IsChannelList(string field) => ChannelListSet.Contains(field);

        public static bool IsSecret(string field) => ValueSet.Contains(field) || ChannelListSet.Contains(field);
    }
}
