#nullable enable
using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AutopilotMonitor.Agent.V2.Core.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// <see cref="ServerCertificateObserver"/> must never weaken TLS validation: the installed
    /// callback returns exactly the verdict .NET Framework applies without one
    /// (<c>sslPolicyErrors == None</c>) and only records, per host, the issuer as evidence.
    /// </summary>
    public sealed class ServerCertificateObserverTests
    {
        private const string Host = "backend.example";
        private const string OtherHost = "device.example";

        internal static X509Certificate2 SelfSigned(string subject)
        {
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            }
        }

        private static Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> AttachedCallback(ServerCertificateObserver observer)
        {
            var handler = new HttpClientHandler();
            observer.Attach(handler);
            return handler.ServerCertificateCustomValidationCallback!;
        }

        private static HttpRequestMessage RequestTo(string host) =>
            new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/agent/config");

        [Theory]
        [InlineData(SslPolicyErrors.None, true)]
        [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable, false)]
        [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch, false)]
        [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false)]
        [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch, false)]
        [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateChainErrors, false)]
        [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, false)]
        [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, false)]
        public void Callback_accepts_only_a_certificate_without_policy_errors(SslPolicyErrors errors, bool expected)
        {
            using var certificate = SelfSigned("CN=Example Inspection CA");
            using var request = RequestTo(Host);
            var observer = new ServerCertificateObserver();
            var callback = AttachedCallback(observer);

            Assert.Equal(expected, callback(request, certificate, null!, errors));
            // Recorded whatever the verdict: a rejected inspection certificate is evidence too.
            Assert.Equal(certificate.Issuer, observer.IssuerFor(Host));
        }

        [Theory]
        [InlineData(SslPolicyErrors.None, true)]
        [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false)]
        public void A_handshake_without_a_request_keeps_its_verdict_and_is_not_recorded(SslPolicyErrors errors, bool expected)
        {
            using var certificate = SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            var callback = AttachedCallback(observer);

            Assert.Equal(expected, callback(null!, certificate, null!, errors));

            // No host, no fact: the certificate is never filed under another address.
            Assert.Null(observer.IssuerFor(Host));
            Assert.Null(observer.IssuerFor(null));
            Assert.Null(observer.IssuerFor(string.Empty));
            Assert.Null(observer.RejectionFor(Host));
            Assert.Null(observer.RejectionFor(null));
        }

        [Fact]
        public void Each_host_keeps_its_own_certificate()
        {
            using var backend = SelfSigned("CN=Example Backend CA");
            using var inspection = SelfSigned("CN=Example Inspection CA");
            using var toHost = RequestTo(Host);
            using var toOtherHost = RequestTo(OtherHost);
            var observer = new ServerCertificateObserver();
            var callback = AttachedCallback(observer);

            Assert.Null(observer.IssuerFor(Host));
            callback(toHost, backend, null!, SslPolicyErrors.None);
            Assert.Null(observer.IssuerFor(OtherHost));
            callback(toOtherHost, inspection, null!, SslPolicyErrors.RemoteCertificateChainErrors);

            // The certificate of one address is no evidence about the other.
            Assert.Equal(backend.Issuer, observer.IssuerFor(Host));
            Assert.Equal(inspection.Issuer, observer.IssuerFor(OtherHost));
            Assert.Null(observer.RejectionFor(Host));
            Assert.Equal(inspection.Issuer, observer.RejectionFor(OtherHost)!.Issuer);
        }

        [Fact]
        public void The_last_handshake_for_a_host_wins()
        {
            using var first = SelfSigned("CN=Example Backend CA");
            using var second = SelfSigned("CN=Example Inspection CA");
            using var request = RequestTo(Host);
            var observer = new ServerCertificateObserver();
            var callback = AttachedCallback(observer);

            callback(request, first, null!, SslPolicyErrors.None);
            callback(request, second, null!, SslPolicyErrors.None);

            Assert.Equal(second.Issuer, observer.IssuerFor(Host));
        }

        [Fact]
        public void A_host_is_found_whatever_its_case()
        {
            using var certificate = SelfSigned("CN=Example Backend CA");
            var observer = new ServerCertificateObserver();

            observer.Validate("Backend.Example", certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);

            Assert.Equal(certificate.Issuer, observer.IssuerFor("backend.example"));
            Assert.NotNull(observer.RejectionFor("BACKEND.EXAMPLE"));
        }

        [Fact]
        public void Missing_certificate_is_rejected_and_keeps_the_issuer_the_host_showed_before()
        {
            using var certificate = SelfSigned("CN=Example Backend CA");
            using var request = RequestTo(Host);
            var observer = new ServerCertificateObserver();
            var callback = AttachedCallback(observer);
            callback(request, certificate, null!, SslPolicyErrors.None);

            Assert.False(callback(request, null!, null!, SslPolicyErrors.RemoteCertificateNotAvailable));
            Assert.Equal(certificate.Issuer, observer.IssuerFor(Host));
        }

        [Fact]
        public void Missing_certificate_at_a_host_never_seen_leaves_no_issuer()
        {
            using var certificate = SelfSigned("CN=Example Backend CA");
            var observer = new ServerCertificateObserver();
            observer.Validate(OtherHost, certificate, null, SslPolicyErrors.None);

            Assert.False(observer.Validate(Host, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));

            Assert.Null(observer.IssuerFor(Host));
            Assert.NotNull(observer.RejectionFor(Host));
        }

        [Fact]
        public void Long_issuer_is_capped()
        {
            using var certificate = SelfSigned($"CN=Example Inspection CA, O={new string('o', 200)}");
            var observer = new ServerCertificateObserver();

            observer.Validate(Host, certificate, null, SslPolicyErrors.None);

            var issuer = observer.IssuerFor(Host)!;
            Assert.Equal(ServerCertificateObserver.MaxIssuerLength, issuer.Length);
            Assert.StartsWith(issuer, certificate.Issuer, StringComparison.Ordinal);
        }

        // ── the rejected certificate: who issued it and why it was refused ──

        [Fact]
        public void A_rejected_certificate_is_kept_with_its_issuer_and_chain_status()
        {
            using var certificate = SelfSigned("CN=Example Inspection CA");
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            // A real chain: self-signed and in no store, so Windows reports an untrusted root.
            Assert.False(chain.Build(certificate));
            var observer = new ServerCertificateObserver();

            Assert.False(observer.Validate(Host, certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors));

            var rejection = observer.RejectionFor(Host)!;
            Assert.Equal(certificate.Issuer, rejection.Issuer);
            Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, rejection.PolicyErrors);
            Assert.True(rejection.ChainStatus.HasFlag(X509ChainStatusFlags.UntrustedRoot));
        }

        [Fact]
        public void A_passing_validation_clears_the_rejection_of_its_host_only()
        {
            using var certificate = SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate(Host, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);
            observer.Validate(OtherHost, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);
            Assert.NotNull(observer.RejectionFor(Host));

            observer.Validate(Host, certificate, null, SslPolicyErrors.None);

            Assert.Null(observer.RejectionFor(Host));
            Assert.NotNull(observer.RejectionFor(OtherHost));
        }

        [Fact]
        public void A_missing_certificate_is_a_rejection_without_an_issuer()
        {
            using var earlier = SelfSigned("CN=Example Backend CA");
            var observer = new ServerCertificateObserver();
            observer.Validate(Host, earlier, null, SslPolicyErrors.None);

            Assert.False(observer.Validate(Host, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));

            // The issuer of an earlier connection is not this handshake's evidence.
            var rejection = observer.RejectionFor(Host)!;
            Assert.Null(rejection.Issuer);
            Assert.Equal(
                "TLS trust failure: backend.example presented no server certificate (RemoteCertificateNotAvailable).",
                rejection.Describe(Host));
        }

        [Fact]
        public void Only_a_trust_failure_gets_the_rejection()
        {
            using var certificate = SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate(Host, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);

            Assert.NotNull(observer.RejectionFor(Host));
            Assert.Same(observer.RejectionFor(Host), observer.RejectionBehind(InterceptionFixtures.TrustFailure(), Host));
            // A rejection seen earlier never explains a failure of another kind.
            Assert.Null(observer.RejectionBehind(InterceptionFixtures.NameResolutionFailure(), Host));
            Assert.Null(observer.RejectionBehind(null, Host));
        }

        [Fact]
        public void A_trust_failure_is_explained_only_by_the_rejection_of_its_own_host()
        {
            using var certificate = SelfSigned("CN=Example Inspection CA");
            var observer = new ServerCertificateObserver();
            observer.Validate(Host, certificate, null, SslPolicyErrors.RemoteCertificateChainErrors);

            Assert.Null(observer.RejectionBehind(InterceptionFixtures.TrustFailure(), OtherHost));
            Assert.Null(observer.RejectionBehind(InterceptionFixtures.TrustFailure(), null));
        }

        [Fact]
        public void A_trust_failure_without_a_seen_certificate_has_no_rejection()
        {
            Assert.Null(new ServerCertificateObserver().RejectionBehind(InterceptionFixtures.TrustFailure(), Host));
        }

        // ── the wording: facts, the same whoever issued the certificate ──

        [Theory]
        [InlineData(InterceptionFixtures.InspectionIssuer)]
        [InlineData("CN=Example Issuing CA, O=Microsoft Corporation, C=US")]
        public void A_rejected_certificate_is_described_with_host_issuer_and_reason(string issuer)
        {
            var rejection = new ServerCertificateRejection(
                issuer, SslPolicyErrors.RemoteCertificateChainErrors, X509ChainStatusFlags.UntrustedRoot);

            // The device does not know which issuer the host should have: one wording for all.
            Assert.Equal(
                "TLS trust failure: backend.example presented a server certificate issued by \"" + issuer + "\" " +
                "(RemoteCertificateChainErrors; UntrustedRoot). " +
                "If that issuer belongs to a proxy or security product, exclude backend.example from TLS inspection; " +
                "otherwise check the device clock and its root certificates.",
                rejection.Describe(Host));
        }

        [Fact]
        public void Without_chain_status_only_the_policy_errors_are_named()
        {
            var rejection = new ServerCertificateRejection(
                InterceptionFixtures.InspectionIssuer, SslPolicyErrors.RemoteCertificateChainErrors, X509ChainStatusFlags.NoError);

            Assert.Contains("\" (RemoteCertificateChainErrors). If that issuer", rejection.Describe(Host));
        }

        [Theory]
        [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch)]
        [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)]
        public void A_certificate_for_another_name_points_at_the_route(SslPolicyErrors errors)
        {
            var rejection = new ServerCertificateRejection(
                InterceptionFixtures.InspectionIssuer, errors, X509ChainStatusFlags.NoError);

            var text = rejection.Describe(Host);

            Assert.EndsWith(
                $"issued by \"{InterceptionFixtures.InspectionIssuer}\" ({errors}). " +
                "The certificate does not name this host: DNS or the network path leads somewhere else.",
                text);
            Assert.DoesNotContain("TLS inspection", text);
        }
    }
}
