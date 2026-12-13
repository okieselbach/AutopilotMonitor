using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Security;

/// <summary>
/// The certificate of a caller's TLS handshake, as the platform hands it to the backend: the one
/// place that reads the header and decodes its value.
/// <para>
/// Validation of a device (<see cref="SecurityValidator"/>) and the health route of the app for
/// devices both read it here. The health route names what it was handed, and the availability
/// probe proves on every run that this is the certificate of its connection and not one a request
/// header carried (<c>DeviceApiAvailabilityProbe</c>). A second source for the certificate, or a
/// second way to decode it, would be outside that proof.
/// </para>
/// </summary>
internal static class HandshakeCertificate
{
    /// <summary>Set by the platform from the handshake; it replaces any copy a caller sends.</summary>
    internal const string HeaderName = "X-ARR-ClientCert";

    /// <summary>
    /// Response header of the health route at the app for devices: the SHA-256 thumbprint of the
    /// certificate the request was handed.
    /// </summary>
    internal const string Sha256ResponseHeader = "X-Client-Cert-Sha256";

    /// <summary>The value of the header; null when the request carries none.</summary>
    internal static string? HeaderValue(HttpRequestData req)
        => req.Headers.TryGetValues(HeaderName, out var values) ? values.FirstOrDefault() : null;

    /// <summary>
    /// Decodes a header value. Throws on a value that is no certificate. The caller bounds its
    /// length first (<see cref="CertificateValidator.MaxCertHeaderLength"/>).
    /// </summary>
    internal static X509Certificate2 Decode(string headerValue)
    {
        // Azure App Service may URL-encode the header value.
        if (headerValue.Contains('%'))
            headerValue = Uri.UnescapeDataString(headerValue);

        return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(headerValue));
    }

    /// <summary>
    /// SHA-256 thumbprint of the certificate the request was handed. Null when it was handed none,
    /// or a value that is no certificate; both are logged, and neither fails the caller.
    /// </summary>
    internal static string? Sha256Thumbprint(HttpRequestData req, ILogger logger)
    {
        var value = HeaderValue(req);
        if (string.IsNullOrEmpty(value))
        {
            logger.LogWarning("Handshake certificate: the platform handed this request no client certificate");
            return null;
        }

        if (value.Length > CertificateValidator.MaxCertHeaderLength)
        {
            logger.LogWarning(
                "Handshake certificate: the value the platform handed over is too large to read ({Length} > {Max})",
                value.Length, CertificateValidator.MaxCertHeaderLength);
            return null;
        }

        try
        {
            using var certificate = Decode(value);
            return certificate.GetCertHashString(HashAlgorithmName.SHA256);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Handshake certificate: the value the platform handed over is no certificate");
            return null;
        }
    }
}
