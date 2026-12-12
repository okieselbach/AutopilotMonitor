<#
.SYNOPSIS
    Creates a self-signed TLS client certificate that exists only in this process.

.DESCRIPTION
    The Function App for devices asks every caller for a TLS client certificate before a request
    reaches the backend. Its platform takes any certificate; the backend checks one only on the
    routes a device authenticates at. A step that asks such an app for its health or its role
    therefore needs a certificate, and one that means nothing: this one is created in memory,
    never written to disk, trusted by nothing, and gone when the step ends.

.OUTPUTS
    System.Security.Cryptography.X509Certificates.X509Certificate2, with its private key.

.EXAMPLE
    $certificate = & "$PSScriptRoot/New-ThrowawayClientCertificate.ps1"
    Invoke-RestMethod -Uri "$baseUrl/api/health" -Certificate $certificate
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$key = [System.Security.Cryptography.RSA]::Create(2048)
$request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
    'CN=ci-probe', $key,
    [System.Security.Cryptography.HashAlgorithmName]::SHA256,
    [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)

# Backdated a little: a clock that runs behind must not see a certificate from the future.
return $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(1))
