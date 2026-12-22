using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;

namespace AutopilotMonitor.Functions.Helpers
{
    /// <summary>
    /// Hides secrets in stored rows on their way out: audit entries (read by roles that see the settings
    /// redacted) and the raw table surface (its answers end up in an AI assistant's transcript). The rows
    /// themselves stay as they are; the restore of a configuration needs the real values.
    /// </summary>
    internal static class StoredSecrets
    {
        internal const string BootstrapEntityType = "BootstrapSession";
        private const string CodeMask = "****";

        // The text goes on as a string inside a JSON answer, which escapes it once more.
        private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly string[] SecretNames = ConfigSecretFields.Values.Concat(ConfigSecretFields.ChannelLists).ToArray();

        /// <summary>
        /// A bootstrap code redeems for a token without a sign-in, so an audit entry names it by its first
        /// two characters. Masking a masked code changes nothing.
        /// </summary>
        public static string MaskBootstrapCode(string? code)
            => string.IsNullOrEmpty(code) ? string.Empty : code.Substring(0, Math.Min(2, code.Length)) + CodeMask;

        /// <summary>The entity id of an audit entry as it may be shown.</summary>
        public static string AuditEntityId(string? entityType, string? entityId)
            => string.Equals(entityType, BootstrapEntityType, StringComparison.OrdinalIgnoreCase)
                ? MaskBootstrapCode(entityId)
                : entityId ?? string.Empty;

        /// <summary>
        /// The details of an audit entry, or the diff of a configuration snapshot, with every secret field
        /// described instead of quoted. Anything else comes back unchanged.
        /// </summary>
        public static string AuditDetails(string? details)
            => Rewrite(details, (_, value) => ConfigDiffHelper.HideStoredValue(value));

        /// <summary>A raw table row with its secrets hidden. The row is changed in place.</summary>
        public static Dictionary<string, object?> InRow(string table, Dictionary<string, object?> row)
        {
            switch (table)
            {
                case Constants.TableNames.TenantConfiguration:
                case Constants.TableNames.AdminConfiguration:
                    foreach (var column in row.Keys.Where(ConfigSecretFields.IsSecret).ToList())
                        row[column] = ConfigValue(column, row[column]?.ToString());
                    break;
                case Constants.TableNames.ConfigurationBackups:
                    Replace(row, "EntityJson", json => Rewrite(json, ConfigValue));
                    Replace(row, "DiffJson", AuditDetails);
                    break;
                case Constants.TableNames.AuditLogs:
                    Replace(row, "Details", AuditDetails);
                    Replace(row, "EntityId", id => AuditEntityId(row.GetValueOrDefault("EntityType")?.ToString(), id));
                    break;
            }
            return row;
        }

        private static void Replace(Dictionary<string, object?> row, string column, Func<string, string> hide)
        {
            if (row.TryGetValue(column, out var value) && value != null)
                row[column] = hide(value.ToString() ?? string.Empty);
        }

        private static string ConfigValue(string field, string? value)
            => string.IsNullOrEmpty(value) ? string.Empty
                : ConfigSecretFields.IsChannelList(field) ? NotificationChannel.RedactList(value)
                : Constants.RedactedSecretPlaceholder;

        private static string Rewrite(string? json, Func<string, string?, string> hide)
        {
            if (string.IsNullOrEmpty(json) || !SecretNames.Any(name => json.Contains(name, StringComparison.OrdinalIgnoreCase)))
                return json ?? string.Empty;

            try
            {
                if (JsonNode.Parse(json) is JsonObject fields)
                {
                    foreach (var name in fields.Select(f => f.Key).Where(ConfigSecretFields.IsSecret).ToList())
                        fields[name] = hide(name, fields[name]?.ToString());
                    return fields.ToJsonString(Readable);
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                // Not JSON, or the same key twice: handled like any other text below.
            }
            // It names a secret field and cannot be read: nothing of it is safe to show.
            return Constants.RedactedSecretPlaceholder;
        }
    }
}
