using System;
using System.Collections.Generic;
using System.Text;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// The issuer distinguished name of the server certificate a device saw on its connection to the
    /// backend. The backend's own certificate comes from a Microsoft CA, so any other issuer means
    /// something on the network path terminates TLS (an inspecting proxy names its product there).
    /// Evidence only, never a trust decision.
    /// </summary>
    public static class ServerCertificateIssuer
    {
        private const string MicrosoftOrganization = "O=Microsoft Corporation";

        /// <summary>True when the issuer names Microsoft as its organization (ordinal match).</summary>
        public static bool IsMicrosoft(string? issuer) =>
            issuer != null && issuer.IndexOf(MicrosoftOrganization, StringComparison.Ordinal) >= 0;

        /// <summary>
        /// A short name for display: the CN, else the O, else the whole value. Quoted values lose their
        /// quotes ("CN=\"Example Root CA \"" ⇒ "Example Root CA"); a value cut short keeps what is left.
        /// </summary>
        public static string DisplayName(string issuer)
        {
            if (issuer == null) throw new ArgumentNullException(nameof(issuer));

            string? organization = null;
            foreach (var (key, value) in RelativeNames(issuer))
            {
                if (value.Length == 0) continue;
                if (string.Equals(key, "CN", StringComparison.OrdinalIgnoreCase)) return value;
                if (organization == null && string.Equals(key, "O", StringComparison.OrdinalIgnoreCase)) organization = value;
            }
            return organization ?? issuer.Trim();
        }

        /// <summary>The key=value parts of a distinguished name; commas inside quotes do not split.</summary>
        private static IEnumerable<(string Key, string Value)> RelativeNames(string distinguishedName)
        {
            var part = new StringBuilder();
            var inQuotes = false;
            foreach (var ch in distinguishedName)
            {
                if (ch == '"') inQuotes = !inQuotes;
                if (ch == ',' && !inQuotes)
                {
                    if (TrySplit(part.ToString(), out var name)) yield return name;
                    part.Clear();
                    continue;
                }
                part.Append(ch);
            }
            if (TrySplit(part.ToString(), out var last)) yield return last;
        }

        private static bool TrySplit(string part, out (string Key, string Value) name)
        {
            name = default;
            var separator = part.IndexOf('=');
            if (separator <= 0) return false;
            var value = part.Substring(separator + 1).Trim();
            if (value.StartsWith("\"", StringComparison.Ordinal)) value = value.Substring(1);
            if (value.EndsWith("\"", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 1);
            name = (part.Substring(0, separator).Trim(), value.Trim());
            return true;
        }
    }
}
