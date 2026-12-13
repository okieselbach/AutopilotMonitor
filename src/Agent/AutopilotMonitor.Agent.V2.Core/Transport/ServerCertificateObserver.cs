#nullable enable
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;

namespace AutopilotMonitor.Agent.V2.Core.Transport
{
    /// <summary>
    /// Remembers, for each host a backend <see cref="HttpClientHandler"/> sent a request to, what
    /// the server certificate of the last TLS handshake on the way there looked like: its issuer,
    /// and when the handshake was rejected, why. Host and issuer are the facts the agent reports
    /// with a failure that did not come from the backend. Whether an issuer is the expected one
    /// for a host is not decided on the device: a renewal can change the issuer of the backend's
    /// certificate, so the reader of the report judges it.
    /// <para>
    /// Kept per host: one handler talks to more than one backend address in a run, and the
    /// certificate of one address is no evidence about another. The host is the one the request
    /// was created for. .NET Framework hands the callback that same request for the handshake
    /// with the target of a redirect too, and rewrites the request's URI to that target once the
    /// response is there (measured on 4.8). So a caller reads the host before it sends, and the
    /// entry of a host holds the certificate behind the last answer on the way to it, a redirect
    /// included. A handshake whose host is unknown is not kept at all.
    /// </para>
    /// <para>
    /// Observation only: the callback returns exactly <c>sslPolicyErrors == None</c>, the verdict
    /// .NET Framework applies to a client connection without a callback, so validation is never
    /// weakened. The callback runs during the handshake of a new connection; a reused keep-alive
    /// connection is not validated again.
    /// </para>
    /// </summary>
    public sealed class ServerCertificateObserver
    {
        /// <summary>Longest issuer kept. The CN leads the distinguished name and survives the cut.</summary>
        internal const int MaxIssuerLength = 128;

        private readonly ConcurrentDictionary<string, HostEvidence> _byHost =
            new ConcurrentDictionary<string, HostEvidence>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Issuer of the server certificate presented last on the way to <paramref name="host"/>,
        /// whatever the verdict on it. Null before the first handshake for that host.
        /// </summary>
        public string? IssuerFor(string? host) => Find(host)?.Issuer;

        /// <summary>
        /// The certificate the last handshake for <paramref name="host"/> rejected. Null before
        /// the first handshake and after one that passed, so a later failure of another kind
        /// never carries old evidence.
        /// </summary>
        internal ServerCertificateRejection? RejectionFor(string? host) => Find(host)?.Rejection;

        /// <summary>Installs the observing validation callback on <paramref name="handler"/>.</summary>
        public void Attach(HttpClientHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            handler.ServerCertificateCustomValidationCallback =
                (request, certificate, chain, sslPolicyErrors) =>
                    Validate(request?.RequestUri?.Host, certificate, chain, sslPolicyErrors);
        }

        /// <summary>Records the issuer and a rejection for <paramref name="host"/>, and returns the unchanged default verdict.</summary>
        internal bool Validate(string? host, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
        {
            var accepted = sslPolicyErrors == SslPolicyErrors.None;
            try
            {
                if (!string.IsNullOrEmpty(host))
                {
                    var issuer = IssuerOf(certificate);
                    var rejection = accepted
                        ? null
                        : new ServerCertificateRejection(issuer, sslPolicyErrors, ChainStatusOf(chain));
                    // A handshake without a certificate keeps the issuer the host showed before.
                    _byHost.AddOrUpdate(
                        host!,
                        _ => new HostEvidence(issuer, rejection),
                        (_, earlier) => new HostEvidence(issuer ?? earlier.Issuer, rejection));
                }
            }
            catch
            {
                // Observation must never fail a handshake.
            }
            return accepted;
        }

        /// <summary>
        /// The rejected certificate behind a failed send to <paramref name="host"/>: non-null only
        /// when <paramref name="failure"/> is a <see cref="WebExceptionStatus.TrustFailure"/> and
        /// the certificate of that host's handshake is known.
        /// </summary>
        public ServerCertificateRejection? RejectionBehind(Exception? failure, string? host) =>
            TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.TrustFailure) ? RejectionFor(host) : null;

        private HostEvidence? Find(string? host) =>
            !string.IsNullOrEmpty(host) && _byHost.TryGetValue(host!, out var evidence) ? evidence : null;

        private static string? IssuerOf(X509Certificate2? certificate)
        {
            var issuer = certificate?.Issuer;
            if (string.IsNullOrEmpty(issuer)) return null;
            return issuer!.Length > MaxIssuerLength ? issuer.Substring(0, MaxIssuerLength) : issuer;
        }

        private static X509ChainStatusFlags ChainStatusOf(X509Chain? chain)
        {
            var flags = X509ChainStatusFlags.NoError;
            if (chain == null) return flags;
            foreach (var status in chain.ChainStatus)
                flags |= status.Status;
            return flags;
        }

        private sealed class HostEvidence
        {
            public HostEvidence(string? issuer, ServerCertificateRejection? rejection)
            {
                Issuer = issuer;
                Rejection = rejection;
            }

            public string? Issuer { get; }

            public ServerCertificateRejection? Rejection { get; }
        }
    }

    /// <summary>
    /// What a rejected TLS handshake showed: who issued the server certificate and why Windows
    /// refused it.
    /// </summary>
    public sealed class ServerCertificateRejection
    {
        public ServerCertificateRejection(string? issuer, SslPolicyErrors policyErrors, X509ChainStatusFlags chainStatus)
        {
            Issuer = issuer;
            PolicyErrors = policyErrors;
            ChainStatus = chainStatus;
        }

        /// <summary>Issuer distinguished name; null when the server presented no certificate.</summary>
        public string? Issuer { get; }

        public SslPolicyErrors PolicyErrors { get; }

        /// <summary>The status of every chain element combined, e.g. <c>UntrustedRoot</c> or <c>NotTimeValid</c>.</summary>
        public X509ChainStatusFlags ChainStatus { get; }

        /// <summary>
        /// One line: which host, who issued its certificate, why Windows refused it, what to do.
        /// The same words whoever the issuer is: the device does not know which issuer the host
        /// should have. Host and issuer lead because <c>RegistrationFailureSummary.LastError</c>
        /// keeps only 256 characters: the backend's host and a full-length issuer fit in them.
        /// </summary>
        public string Describe(string host)
        {
            var reason = ChainStatus == X509ChainStatusFlags.NoError
                ? PolicyErrors.ToString()
                : $"{PolicyErrors}; {ChainStatus}";

            if (Issuer == null)
                return $"TLS trust failure: {host} presented no server certificate ({reason}).";

            var hint = (PolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0
                ? "The certificate does not name this host: DNS or the network path leads somewhere else."
                : $"If that issuer belongs to a proxy or security product, exclude {host} from TLS inspection; " +
                  "otherwise check the device clock and its root certificates.";
            return $"TLS trust failure: {host} presented a server certificate issued by \"{Issuer}\" ({reason}). {hint}";
        }
    }
}
