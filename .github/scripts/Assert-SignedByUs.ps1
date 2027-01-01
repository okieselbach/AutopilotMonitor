<#
.SYNOPSIS
    Fails unless every file carries our valid, timestamped Authenticode signature.

.DESCRIPTION
    Every workflow step that signs something runs this on the result before anything is
    uploaded. Who "we" are and how a signer is compared comes from the installer itself
    (dot-sourced; its entry guard keeps that side-effect free), so a release cannot pass here
    and be refused by the devices.

    Returns one signature object per file.

.EXAMPLE
    ./.github/scripts/Assert-SignedByUs.ps1 -Path scripts/Bootstrap/Start-AutopilotMonitor.ps1
#>
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path
)

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot '../../scripts/Bootstrap/Install-AutopilotMonitor.ps1')

$problems = @()
foreach ($file in $Path) {
    $name = Split-Path -Leaf $file
    $signature = Get-AuthenticodeSignature -FilePath $file
    if ("$($signature.Status)" -ne 'Valid') {
        $problems += "${name}: signature status is '$($signature.Status)', expected 'Valid'."
        continue
    }
    # Without a timestamp the signature dies with the certificate.
    if (-not $signature.TimeStamperCertificate) {
        $problems += "${name}: the signature carries no RFC-3161 timestamp."
        continue
    }
    if (-not (Test-PublisherSubject -Subject $signature.SignerCertificate.Subject -Expected $ExpectedPublisher)) {
        $problems += "${name}: signed by '$($signature.SignerCertificate.Subject)', expected '$ExpectedPublisher'."
        continue
    }
    Write-Host "${name}: Valid, timestamped, signer $($signature.SignerCertificate.Subject.Split(',')[0])"
    $signature
}

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host "::error::$_" }
    throw "Signature check failed: $($problems -join ' ')"
}
