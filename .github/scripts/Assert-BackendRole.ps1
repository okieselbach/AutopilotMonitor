<#
.SYNOPSIS
    Fails unless a role-bound backend app answers as its role says, asked from outside.

.DESCRIPTION
    One build runs as more than one Function App; the setting BackendRole tells each which routes
    are its own. With a wrong or missing role an app would serve what its platform cannot protect,
    so every backend deploy asks the live app:

      portal  A route a device authenticates at with its client certificate is refused with 421:
              nothing in front of this app verifies such a certificate.

      device  - Without a client certificate the platform refuses the request (403) before the
                backend sees it.
              - With one, a device route is served: the config route asked without a tenant
                answers 400, which reads no credential and raises no security event.
              - With one, a route that authenticates another way is refused with 421: one
                that needs no sign-in, and one that needs a portal sign-in, asked without
                it. The refusal comes before any sign-in is looked at.

    An answer that has to come from the backend is checked for the echo of the request's
    X-Correlation-ID: the backend returns it on every response it writes, the platform's own
    pages never carry it.

.PARAMETER BaseUrl
    The host to ask, from Get-Endpoints.ps1.

.PARAMETER Role
    The role the app behind that host must keep to.

.EXAMPLE
    ./Assert-BackendRole.ps1 -BaseUrl $env:DEVICE_API_BASE_URL -Role device
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^https://')][string]$BaseUrl,
    [Parameter(Mandatory = $true)][ValidateSet('portal', 'device')][string]$Role
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# One request. FromBackend says whether the answer carries the echo of the id this request sent.
function Invoke-Probe {
    param(
        [Parameter(Mandatory = $true)][string]$Method,
        [Parameter(Mandatory = $true)][string]$Path,
        [System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
        [string]$Body
    )
    $correlationId = [guid]::NewGuid().ToString()
    $request = @{
        Uri                = "$BaseUrl$Path"
        Method             = $Method
        Headers            = @{ 'X-Correlation-ID' = $correlationId }
        SkipHttpErrorCheck = $true
        TimeoutSec         = 30
    }
    if ($Certificate) { $request.Certificate = $Certificate }
    if ($Body) { $request.Body = $Body; $request.ContentType = 'application/json' }

    $response = Invoke-WebRequest @request
    $echo = $null
    $fromBackend = $response.Headers.TryGetValue('X-Correlation-ID', [ref]$echo) -and (@($echo) -contains $correlationId)
    return [pscustomobject]@{ Status = [int]$response.StatusCode; FromBackend = [bool]$fromBackend }
}

function Assert-Answer {
    param($Probe, [int]$Status, [bool]$FromBackend, [string]$What)
    if ($Probe.Status -ne $Status -or $Probe.FromBackend -ne $FromBackend) {
        $expected = "$Status from the $(if ($FromBackend) { 'backend' } else { 'platform' })"
        $actual = "$($Probe.Status) from the $(if ($Probe.FromBackend) { 'backend' } else { 'platform or something else' })"
        throw "$BaseUrl does not keep to the role '$Role': $What must answer $expected, it answered $actual."
    }
}

switch ($Role) {
    'portal' {
        $deviceRoute = Invoke-Probe -Method Post -Path '/api/agent/telemetry' -Body '{}'
        Assert-Answer $deviceRoute 421 $true 'a device route'
        Write-Host "$BaseUrl refuses device routes (421)."
    }
    'device' {
        $certificate = & "$PSScriptRoot/New-ThrowawayClientCertificate.ps1"

        $bare = Invoke-Probe -Method Get -Path '/api/health'
        Assert-Answer $bare 403 $false 'a request without a client certificate'

        $deviceRoute = Invoke-Probe -Method Get -Path '/api/agent/config' -Certificate $certificate
        Assert-Answer $deviceRoute 400 $true 'the config route asked without a tenant'

        $otherRoute = Invoke-Probe -Method Get -Path '/api/stats/platform' -Certificate $certificate
        Assert-Answer $otherRoute 421 $true 'a route no client certificate authenticates'

        $signedInRoute = Invoke-Probe -Method Get -Path '/api/health/detailed' -Certificate $certificate
        Assert-Answer $signedInRoute 421 $true 'a route that needs a portal sign-in, asked without one'

        Write-Host "$BaseUrl takes no request without a client certificate (403), serves device routes and refuses every other route (421)."
    }
}
