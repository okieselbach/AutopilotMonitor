#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Harness
{
    /// <summary>
    /// A TLS server on a loopback port that offers a self-signed certificate to one client and
    /// ends with that handshake. Nothing is added to a certificate store, so the certificate
    /// stays untrusted and a client that validates rejects it. Only a real handshake shows what
    /// the framework hands a validation callback; a hand-built exception chain carries what its
    /// author believed.
    /// </summary>
    internal sealed class LoopbackTlsServer : IDisposable
    {
        public const string Host = "127.0.0.1";

        private readonly CngKey _key;
        private readonly TcpListener _listener;

        /// <param name="subject">Subject and issuer of the certificate.</param>
        /// <param name="namesItsAddress">
        /// True: the certificate names 127.0.0.1, as the one an inspecting proxy mints names the
        /// host it stands in for, and only its issuer is unknown to Windows. False: it names
        /// nobody, like the certificate of whatever a wrong route leads to.
        /// </param>
        public LoopbackTlsServer(string subject, bool namesItsAddress)
        {
            // A named software key, removed again by Dispose: Schannel cannot use an ephemeral one.
            _key = CreateKey("apm-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var rsa = new RSACng(_key))
                {
                    var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    if (namesItsAddress)
                    {
                        var names = new SubjectAlternativeNameBuilder();
                        names.AddIpAddress(IPAddress.Loopback);
                        // Older name matching compares an address with the DNS names only.
                        names.AddDnsName(Host);
                        request.CertificateExtensions.Add(names.Build());
                    }
                    Certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                }

                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                Served = ServeOneHandshakeAsync();
            }
            catch
            {
                _key.Delete();
                throw;
            }
        }

        public X509Certificate2 Certificate { get; }

        public int Port { get; }

        public string BaseUrl => $"https://{Host}:{Port}";

        /// <summary>Ends with the one handshake. Faults when the server could not offer its certificate.</summary>
        public Task Served { get; }

        /// <summary>
        /// Waits for the handshake to end and hands on a failure of the server side. The bound only
        /// keeps a client that never connected from hanging the suite.
        /// </summary>
        public async Task EndedAsync()
        {
            if (await Task.WhenAny(Served, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false) != Served)
                throw new TimeoutException("The loopback TLS server saw no handshake within 30 seconds.");
            await Served.ConfigureAwait(false);
        }

        public void Dispose()
        {
            _listener.Stop();
            Certificate.Dispose();
            _key.Delete();
        }

        /// <summary>
        /// The user's key store first. A logon without the user's credentials (a session opened
        /// with an SSH key) may not write there; an elevated one still has the machine's store.
        /// </summary>
        private static CngKey CreateKey(string name)
        {
            try
            {
                return CngKey.Create(CngAlgorithm.Rsa, name, KeyParameters(CngKeyCreationOptions.None));
            }
            catch (CryptographicException)
            {
                return CngKey.Create(CngAlgorithm.Rsa, name, KeyParameters(CngKeyCreationOptions.MachineKey));
            }
        }

        private static CngKeyCreationParameters KeyParameters(CngKeyCreationOptions options)
        {
            var parameters = new CngKeyCreationParameters { KeyUsage = CngKeyUsages.AllUsages, KeyCreationOptions = options };
            parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
            return parameters;
        }

        /// <summary>Accepts one connection and offers the certificate; the client ends the handshake by rejecting it.</summary>
        private async Task ServeOneHandshakeAsync()
        {
            try
            {
                using var connection = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                using var tls = new SslStream(connection.GetStream(), leaveInnerStreamOpen: false);
                await tls.AuthenticateAsServerAsync(
                    Certificate, clientCertificateRequired: false, SslProtocols.Tls12, checkCertificateRevocation: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is AuthenticationException || ex is SocketException || ex is ObjectDisposedException)
            {
                // Expected: the client closes the connection once it has rejected the certificate.
            }
        }
    }
}
