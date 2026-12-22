using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;

namespace AutopilotMonitor.Functions.Helpers
{
    /// <summary>
    /// Compares two configuration objects and returns a dictionary of changed properties.
    /// Used to produce meaningful audit-log details for configuration updates.
    /// <para>
    /// The result is read by roles that see the settings redacted (Operator, Viewer, delegated reader,
    /// Global Reader), so a field of <see cref="ConfigSecretFields"/> is described, never quoted.
    /// </para>
    /// </summary>
    public static class ConfigDiffHelper
    {
        /// <summary>
        /// Properties that are metadata / not user-editable and should be excluded from the diff.
        /// </summary>
        private static readonly HashSet<string> ExcludedProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "PartitionKey", "RowKey", "Timestamp", "ETag",
            "LastUpdated", "UpdatedBy",
            "TenantId", "DomainName", "OnboardedAt"
        };

        internal const string SecretSet = "Set (value hidden)";
        internal const string SecretRemoved = "Removed";
        internal const string SecretChanged = "Changed (value hidden)";
        private const string ChannelLead = "Channel \"";
        private const int MaxChannelNameLength = 60;

        /// <summary>
        /// Compares <paramref name="before"/> and <paramref name="after"/> and returns
        /// a dictionary mapping property names to "oldValue → newValue" strings
        /// for every property whose value changed; a secret field maps to a description of the change.
        /// </summary>
        public static Dictionary<string, string> GetChanges<T>(T before, T after) where T : class
        {
            var changes = new Dictionary<string, string>();
            if (before == null || after == null) return changes;

            foreach (var prop in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead) continue;
                if (ExcludedProperties.Contains(prop.Name)) continue;

                // Skip methods / indexers
                if (prop.GetIndexParameters().Length > 0) continue;

                var oldVal = prop.GetValue(before);
                var newVal = prop.GetValue(after);

                if (Equals(oldVal, newVal)) continue;

                if (ConfigSecretFields.IsSecret(prop.Name))
                {
                    var described = DescribeSecretChange(prop.Name, oldVal as string, newVal as string);
                    if (described != null) changes[prop.Name] = described;
                    continue;
                }

                var oldStr = Sanitize(prop.Name, oldVal);
                var newStr = Sanitize(prop.Name, newVal);
                changes[prop.Name] = $"{oldStr} → {newStr}";
            }

            return changes;
        }

        private static string Sanitize(string propertyName, object? value)
        {
            if (value == null) return "(empty)";

            var str = value.ToString() ?? string.Empty;

            // The known secrets are described above; this catches a text field that only looks like one.
            var nameLower = propertyName.ToLowerInvariant();
            if (value is string && (nameLower.Contains("sas") || nameLower.Contains("webhook") || nameLower.Contains("url"))
                && !string.IsNullOrEmpty(str))
            {
                return str.Length > 20 ? str.Substring(0, 20) + "***" : "***";
            }

            // Truncate very long values (e.g. JSON blobs)
            if (str.Length > 120)
                return str.Substring(0, 120) + "…";

            return str;
        }

        /// <summary>
        /// What a secret field's stored audit text may show. Rows written before the change was described
        /// carry the first characters of the old and the new value: those become the description.
        /// </summary>
        internal static string HideStoredValue(string? text)
        {
            if (text is SecretSet or SecretRemoved or SecretChanged) return text;
            if (text == null) return SecretChanged;
            if (text.StartsWith(ChannelLead, StringComparison.Ordinal)) return text;
            if (text.StartsWith("(empty) → ", StringComparison.Ordinal)) return SecretSet;
            return text.EndsWith(" → (empty)", StringComparison.Ordinal) ? SecretRemoved : SecretChanged;
        }

        /// <summary>Null when neither side has a value.</summary>
        private static string? DescribeSecretChange(string field, string? before, string? after)
        {
            var channelList = ConfigSecretFields.IsChannelList(field);
            if (channelList && DescribeChannels(before, after) is { } channels)
                return channels;
            return (IsEmpty(before), IsEmpty(after)) switch
            {
                (true, true) => null,
                (true, false) => SecretSet,
                (false, true) => SecretRemoved,
                _ => SecretChanged,
            };

            bool IsEmpty(string? value) => string.IsNullOrWhiteSpace(value) || (channelList && value.Trim() == "[]");
        }

        /// <summary>Null when no channel differs, or a list cannot be read.</summary>
        private static string? DescribeChannels(string? before, string? after)
        {
            var old = NotificationChannel.ParseList(before);
            var now = NotificationChannel.ParseList(after);
            if (Unreadable(before, old) || Unreadable(after, now)) return null;

            var parts = new List<string>();
            foreach (var channel in now)
            {
                var known = old.Find(c => string.Equals(c.Id, channel.Id, StringComparison.OrdinalIgnoreCase));
                if (known == null)
                {
                    parts.Add($"{Label(channel)} ({Provider(channel)}) added");
                    continue;
                }
                var changes = DescribeChannel(known, channel).ToList();
                if (changes.Count > 0) parts.Add($"{Label(channel)}: {string.Join(", ", changes)}");
            }
            parts.AddRange(old
                .Where(c => !now.Exists(n => string.Equals(n.Id, c.Id, StringComparison.OrdinalIgnoreCase)))
                .Select(c => $"{Label(c)} ({Provider(c)}) removed"));
            return parts.Count > 0 ? string.Join("; ", parts) : null;

            static bool Unreadable(string? json, List<NotificationChannel> channels)
                => channels.Count == 0 && !string.IsNullOrWhiteSpace(json) && json.Trim() != "[]";
        }

        private static IEnumerable<string> DescribeChannel(NotificationChannel before, NotificationChannel after)
        {
            if (before.Name != after.Name) yield return $"renamed from \"{Short(before.Name)}\"";
            if (before.ProviderType != after.ProviderType) yield return $"type {Provider(before)} → {Provider(after)}";
            if (Part("destination", before.Url, after.Url) is { } destination) yield return destination;
            if (Part("headers", before.CustomHeadersJson, after.CustomHeadersJson) is { } headers) yield return headers;
            if (Part("signing secret", before.SigningSecret, after.SigningSecret) is { } secret) yield return secret;
            foreach (var toggle in typeof(NotificationChannel).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(t => t.PropertyType == typeof(bool)))
            {
                var on = (bool)toggle.GetValue(after)!;
                if ((bool)toggle.GetValue(before)! != on) yield return $"{toggle.Name} {(on ? "on" : "off")}";
            }

            static string? Part(string name, string? old, string? now)
            {
                if ((old ?? string.Empty) == (now ?? string.Empty)) return null;
                return $"{name} {(string.IsNullOrEmpty(old) ? "set" : string.IsNullOrEmpty(now) ? "removed" : "changed")}";
            }
        }

        private static string Label(NotificationChannel channel)
            => $"{ChannelLead}{Short(string.IsNullOrWhiteSpace(channel.Name) ? channel.Id : channel.Name)}\"";

        private static string Provider(NotificationChannel channel) => ((WebhookProviderType)channel.ProviderType).ToString();

        private static string Short(string? name)
            => name is { Length: > MaxChannelNameLength } ? name.Substring(0, MaxChannelNameLength) + "…" : name ?? string.Empty;
    }
}
