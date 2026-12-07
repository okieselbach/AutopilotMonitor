using System;
using System.Diagnostics.CodeAnalysis;

namespace AutopilotMonitor.Shared.Models
{
    /// <summary>
    /// The message of a <see cref="DistressErrorType.ClientCertificateNotReceived"/> report. The agent
    /// writes it with <see cref="Format"/> and the backend reads it with <see cref="TryParse"/> for the
    /// tenant's TLS-inspection notice, so both sides go through this one type. Order: operation,
    /// status, sub-reason, page title, server-certificate issuer. The issuer comes last because the
    /// reporter cuts the message at 256 characters and the issuer's CN leads.
    /// </summary>
    public static class ClientCertificateNotReceivedMessage
    {
        private const string StatusMarker = " http ";
        private const string PageMarker = "; page \"";
        private const string IssuerMarker = "\"; server cert issuer \"";
        private const string NoPageTitle = "(none)";
        private const string UnknownIssuer = "(unknown)";

        /// <summary>The message for one interception, e.g. <c>agent/telemetry http 403 client_certificate_required; page "…"; server cert issuer "…"</c>.</summary>
        public static string Format(string operation, int statusCode, string? foreignReason, string? pageTitle, string? serverCertIssuer) =>
            $"{operation} http {statusCode} {foreignReason}; " +
            $"page \"{pageTitle ?? NoPageTitle}\"; " +
            $"server cert issuer \"{serverCertIssuer ?? UnknownIssuer}\"";

        /// <summary>
        /// Reads a message written by <see cref="Format"/>. The issuer is everything after the last issuer
        /// marker, and its closing quote may be missing when the message was cut. False when a part is
        /// missing.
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

            // "403 client_certificate_required" between the status marker and the page marker.
            var statusAndReason = message.Substring(statusAt + StatusMarker.Length, pageAt - statusAt - StatusMarker.Length);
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
                pageTitle == NoPageTitle ? null : pageTitle,
                issuer.Length == 0 || issuer == UnknownIssuer ? null : issuer);
            return true;
        }
    }

    /// <summary>One <see cref="ClientCertificateNotReceivedMessage"/> read back into its parts.</summary>
    public sealed class ClientCertificateNotReceivedFinding
    {
        public ClientCertificateNotReceivedFinding(string operation, int statusCode, string reason, string? pageTitle, string? serverCertIssuer)
        {
            Operation = operation;
            StatusCode = statusCode;
            Reason = reason;
            PageTitle = pageTitle;
            ServerCertIssuer = serverCertIssuer;
        }

        /// <summary>The agent route that got the answer, e.g. <c>agent/telemetry</c>.</summary>
        public string Operation { get; }

        public int StatusCode { get; }

        /// <summary><c>client_certificate_required</c> (the platform's page) or <c>foreign_response</c> (another page).</summary>
        public string Reason { get; }

        /// <summary>Title of the answering page; null when it had none.</summary>
        public string? PageTitle { get; }

        /// <summary>Issuer of the server certificate the device saw; null when the agent did not know it.</summary>
        public string? ServerCertIssuer { get; }

        /// <summary>
        /// The issuer when it proves TLS inspection: known and not Microsoft. A Microsoft issuer means the
        /// device itself lost its certificate, which has another cause and another remedy.
        /// </summary>
        public string? InspectingIssuer =>
            ServerCertIssuer != null && !ServerCertificateIssuer.IsMicrosoft(ServerCertIssuer) ? ServerCertIssuer : null;
    }
}
