<#
.SYNOPSIS
    Waits until a backend host serves the build that was just deployed, and fails if it does not.

.DESCRIPTION
    A green deploy step only means the package was accepted. /api/health names the version and
    the commit of the build that answers; this script polls it until both match, so that what a
    workflow publishes afterwards records what is being served rather than what was uploaded.

    /api/health is IP rate-limited at 30/min; one poll per 10s stays well under.

    The Function App for devices asks every caller for a TLS client certificate, also on
    /api/health; -ClientCertificate presents one made for this run
    (New-ThrowawayClientCertificate.ps1).

.PARAMETER BaseUrl
    The host to ask, from Get-Endpoints.ps1.

.PARAMETER ExpectedVersion
    The version the build carries.

.PARAMETER ExpectedCommit
    The commit the build was made from. /api/health reports its first seven characters.

.PARAMETER TimeoutMinutes
    How long to wait before the deployment counts as not verified.

.PARAMETER ClientCertificate
    Present a throwaway TLS client certificate. For a host whose platform refuses every request
    without one.

.EXAMPLE
    ./Wait-BackendLive.ps1 -BaseUrl $env:AGENT_API_BASE_URL -ExpectedVersion 1.5.1400 -ExpectedCommit $env:GITHUB_SHA
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^https://')][string]$BaseUrl,
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$ExpectedVersion,
    [Parameter(Mandatory = $true)][ValidatePattern('^[0-9a-f]{7,40}$')][string]$ExpectedCommit,
    [ValidateRange(1, 30)][int]$TimeoutMinutes = 3,
    [switch]$ClientCertificate
)

$ErrorActionPreference = 'Stop'

$commit = $ExpectedCommit.Substring(0, 7)
$request = @{ Uri = "$BaseUrl/api/health"; Method = 'Get'; TimeoutSec = 30 }
if ($ClientCertificate) { $request.Certificate = & "$PSScriptRoot/New-ThrowawayClientCertificate.ps1" }
$deadline = [DateTime]::UtcNow.AddMinutes($TimeoutMinutes)
$attempt = 0

while ([DateTime]::UtcNow -lt $deadline) {
    $attempt++
    try {
        $health = Invoke-RestMethod @request
        if ($health.commitHash -eq $commit -and $health.version -eq $ExpectedVersion) {
            Write-Host "$BaseUrl is live after $attempt attempt(s): $($health.version) @ $($health.commitHash), built $($health.buildUtc)"
            return
        }
        Write-Host "Attempt ${attempt}: $BaseUrl serves $($health.version) @ $($health.commitHash) -- waiting for $ExpectedVersion @ $commit"
    } catch {
        Write-Host "Attempt ${attempt}: $BaseUrl/api/health not answering yet -- $($_.Exception.Message)"
    }
    Start-Sleep -Seconds 10
}

throw "$BaseUrl did not report $ExpectedVersion @ $commit within $TimeoutMinutes minute(s) -- deployment not verified"
