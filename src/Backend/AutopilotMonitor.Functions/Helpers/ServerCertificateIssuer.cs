using System;
using System.Collections.Generic;
using System.Text;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Helpers
{
    /// <summary>
    /// The issuer distinguished name of the server certificate a device saw on its connection to a
    /// backend address, as its agent reports it. The agent states the fact; whether it means TLS
    /// inspection is decided here, when a report is read. Evidence only, never a trust decision.
    /// </summary>
    public static class ServerCertificateIssuer
    {
        /// <summary>
        /// The organizations whose certificate authorities issue the certificates of the backend's own
        /// addresses, as the O of an issuer reads: Microsoft for the platform's host names, DigiCert in
        /// both spellings of its hierarchies for the managed certificates of the custom domains.
        /// <para>
        /// A proxy that inspects TLS presents certificates of a CA its operator runs, under the name
        /// of the product or of its owner. An issuer from this list therefore means the connection
        /// ended at the backend, whichever address the device called. That is why the list is not kept
        /// per host: a renewal that moves an address from one of these organizations to another
        /// changes no verdict.
        /// </para>
        /// <para>
        /// A renewal that brings an organization missing here turns every report of a lost device
        /// certificate into a TLS-inspection finding until the entry is added. ANALYZE-NET-006 carries
        /// the same organizations in its condition.
        /// </para>
        /// </summary>
        internal static readonly IReadOnlyList<string> BackendOrganizations = new[]
        {
            "Microsoft Corporation",
            "DigiCert Inc",
            "DigiCert, Inc.",
        };

        /// <summary>True when the issuer names one of <see cref="BackendOrganizations"/> as its organization (ordinal match).</summary>
        public static bool IsBackendIssuer(string? issuer)
        {
            if (issuer == null) return false;

            foreach (var (key, value) in RelativeNames(issuer))
            {
                if (!string.Equals(key, "O", StringComparison.Ordinal)) continue;
                foreach (var organization in BackendOrganizations)
                {
                    if (string.Equals(value, organization, StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The issuer of a report when it proves TLS inspection: known, and not one of the backend's
        /// own. One of the backend's own means the device itself lost its certificate, which has
        /// another cause and another remedy; an unknown issuer proves nothing.
        /// </summary>
        public static string? InspectingIssuer(ClientCertificateNotReceivedFinding finding) =>
            finding.ServerCertIssuer != null && !IsBackendIssuer(finding.ServerCertIssuer) ? finding.ServerCertIssuer : null;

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
