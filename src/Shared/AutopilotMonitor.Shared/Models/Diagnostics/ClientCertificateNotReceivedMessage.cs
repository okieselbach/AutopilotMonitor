using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// The message of a <see cref="DistressErrorType.ClientCertificateNotReceived"/> report. The agent
    /// writes it with <see cref="Format"/> and the backend reads it with <see cref="TryParse"/> for the
    /// tenant's TLS-inspection notice, so both sides go through this one type. Order: operation,
    /// status, sub-reason, host, page title, server-certificate issuer. The issuer comes last because
    /// the reporter cuts the message at 256 characters and the issuer's CN leads. A message without
    /// the host part comes from an agent that knew a single backend address.
    /// </summary>
    public static class ClientCertificateNotReceivedMessage
    {
        /// <summary>Longest host written: the host must not take the issuer's room in the 256 characters.</summary>
        public const int MaxHostLength = 64;

        private const string StatusMarker = " http ";
        private const string HostMarker = "; host \"";
        private const string PageMarker = "; page \"";
        private const string IssuerMarker = "\"; server cert issuer \"";
        private const string NoPageTitle = "(none)";
        private const string UnknownIssuer = "(unknown)";

        /// <summary>
        /// The message for one interception, e.g.
        /// <c>agent/telemetry http 403 client_certificate_required; host "…"; page "…"; server cert issuer "…"</c>.
        /// <paramref name="host"/> is the host the request went to; the host part is left out when it is unknown.
        /// </summary>
        public static string Format(string operation, int statusCode, string? foreignReason, string? host, string? pageTitle, string? serverCertIssuer) =>
            $"{operation} http {statusCode} {foreignReason}; " +
            HostPart(host) +
            $"page \"{pageTitle ?? NoPageTitle}\"; " +
            $"server cert issuer \"{serverCertIssuer ?? UnknownIssuer}\"";

        /// <summary>
        /// The host as a plain token: letters, digits and <c>. - : [ ]</c>, anything else as <c>_</c>.
        /// A quote in it would end the part early for <see cref="TryParse"/>.
        /// </summary>
        private static string HostPart(string? host)
        {
            if (string.IsNullOrEmpty(host)) return string.Empty;

            var token = new StringBuilder(Math.Min(host!.Length, MaxHostLength));
            foreach (var ch in host)
            {
                if (token.Length == MaxHostLength) break;
                token.Append(IsHostChar(ch) ? ch : '_');
            }
            return $"host \"{token}\"; ";
        }

        private static bool IsHostChar(char ch) =>
            (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9')
            || ch == '.' || ch == '-' || ch == ':' || ch == '[' || ch == ']';

        /// <summary>
        /// Reads a message written by <see cref="Format"/>, with or without the host part. The host is
        /// read only before the page title, which is the answering page's own text. The issuer is
        /// everything after the last issuer marker, and its closing quote may be missing when the
        /// message was cut. False when a part is missing.
        /// </summary>
        public static bool TryParse(string? message, [NotNullWhen(true)] out ClientCertificateNotReceivedFinding? finding)
        {
            finding = null;
            if (string.IsNullOrEmpty(message)) return false;

            var statusAt = message!.IndexOf(StatusMarker, StringComparison.Ordinal);
            if (statusAt <= 0) return false;
            var operation = message.Substring(0, statusAt);

            var pageAt = message.IndexOf(PageMarker, statusAt, StringComparison.Ordinal);
            if (pageAt < 0) return false;
            var titleStart = pageAt + PageMarker.Length;
            // The issuer marker opens with the title's closing quote, so it starts at the title's end at the earliest.
            var issuerAt = message.LastIndexOf(IssuerMarker, StringComparison.Ordinal);
            if (issuerAt < titleStart) return false;

            // "403 client_certificate_required" between the status marker and the page marker,
            // followed by the host part when the agent wrote one.
            var statusAndReason = message.Substring(statusAt + StatusMarker.Length, pageAt - statusAt - StatusMarker.Length);
            string? host = null;
            var hostAt = statusAndReason.IndexOf(HostMarker, StringComparison.Ordinal);
            if (hostAt >= 0)
            {
                var quoted = statusAndReason.Substring(hostAt + HostMarker.Length);
                if (!quoted.EndsWith("\"", StringComparison.Ordinal)) return false;
                host = quoted.Substring(0, quoted.Length - 1);
                statusAndReason = statusAndReason.Substring(0, hostAt);
            }
            var space = statusAndReason.IndexOf(' ');
            var statusText = space < 0 ? statusAndReason : statusAndReason.Substring(0, space);
            if (!int.TryParse(statusText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var statusCode))
                return false;
            var reason = space < 0 ? string.Empty : statusAndReason.Substring(space + 1);

            var pageTitle = message.Substring(titleStart, issuerAt - titleStart);

            var issuer = message.Substring(issuerAt + IssuerMarker.Length);
            if (issuer.EndsWith("\"", StringComparison.Ordinal)) issuer = issuer.Substring(0, issuer.Length - 1);

            finding = new ClientCertificateNotReceivedFinding(
                operation,
                statusCode,
                reason,
                string.IsNullOrEmpty(host) ? null : host,
                pageTitle == NoPageTitle ? null : pageTitle,
                issuer.Length == 0 || issuer == UnknownIssuer ? null : issuer);
            return true;
        }
    }

    /// <summary>One <see cref="ClientCertificateNotReceivedMessage"/> read back into its parts.</summary>
    public sealed class ClientCertificateNotReceivedFinding
    {
        public ClientCertificateNotReceivedFinding(string operation, int statusCode, string reason, string? host, string? pageTitle, string? serverCertIssuer)
        {
            Operation = operation;
            StatusCode = statusCode;
            Reason = reason;
            Host = host;
            PageTitle = pageTitle;
            ServerCertIssuer = serverCertIssuer;
        }

        /// <summary>The agent route that got the answer, e.g. <c>agent/telemetry</c>.</summary>
        public string Operation { get; }

        public int StatusCode { get; }

        /// <summary><c>client_certificate_required</c> (the platform's page) or <c>foreign_response</c> (another page).</summary>
        public string Reason { get; }

        /// <summary>
        /// The host the request went to. Null when the message names none: its agent knew a single
        /// backend address.
        /// </summary>
        public string? Host { get; }

        /// <summary>Title of the answering page; null when it had none.</summary>
        public string? PageTitle { get; }

        /// <summary>Issuer of the server certificate that host presented to the device; null when the agent did not know it.</summary>
        public string? ServerCertIssuer { get; }

        /// <summary>
        /// The issuer when it proves TLS inspection: known and not Microsoft. A Microsoft issuer means the
        /// device itself lost its certificate, which has another cause and another remedy.
        /// </summary>
        public string? InspectingIssuer =>
            ServerCertIssuer != null && !ServerCertificateIssuer.IsMicrosoft(ServerCertIssuer) ? ServerCertIssuer : null;
    }
}
