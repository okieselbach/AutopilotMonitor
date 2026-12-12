<#
.SYNOPSIS
    Brings a role-bound Function App in line with the app that owns the settings: app settings,
    CORS, and the switch-off entries of its background functions.

.DESCRIPTION
    The backend runs as more than one Function App from one build. Settings are maintained at
    one of them (the source); this script copies them to another (the target), so that nobody
    keeps two apps in step by hand. It runs before every backend deploy and on its own from the
    "Sync backend settings" workflow.

    What it writes at the target, in ONE request (every settings write restarts the app):
      - every app setting of the source, except the ones each app owns itself
        (Test-OwnedByEachApp below);
      - `AzureWebJobs.<Function>.Disabled = true` for every function of the build that is not
        HTTP-triggered, when -FunctionsMetadataPath is given;
      - its own memo (below).
    CORS is a second request, sent only when it differs.

    What may be written is decided by three safeguards:
      - The target must already carry `BackendRole=<Role>`. The app that owns the settings
        carries no role, so this script can never write to it.
      - The source must carry neither a role nor a switched-off function: its settings would then
        describe an app that no longer does the background work, and a deploy must not pass that
        by silently.
      - A value somebody set by hand at the target is kept and reported, never overwritten. The
        memo holds a SHA-256 of every value this script wrote last; a target value that matches
        neither the memo nor the source was set by hand. -Force lets the source win. A setting
        that is missing at the target is always restored, and the switch-off entry of a
        background function is always forced back to `true`.

    Nothing this script prints contains a setting value: the repository is public and so are its
    run logs. Names only. Under GitHub Actions every value it reads is registered as a mask, and
    no response body of a failed request reaches an error message.

    Values never pass through PowerShell's JSON reader, which turns date-like strings into
    DateTime objects and would write them back in another format.

.PARAMETER SourceApp
    Function App whose settings and CORS list are the truth.

.PARAMETER TargetApp
    Function App that is brought in line. Must carry BackendRole=<Role> already.

.PARAMETER Role
    The role the target must carry (`portal`, `device`). Mandatory, so that no caller brings an
    app in line under a role it was not built for.

.PARAMETER FunctionsMetadataPath
    functions.metadata of the build that is about to be deployed. With it, every function that
    is not HTTP-triggered gets its switch-off entry BEFORE the package arrives. Without it the
    switch-off entries are left as they are.

.PARAMETER RemoveStaleDisabled
    Also removes switch-off entries of functions the build no longer contains. Only after the
    target serves that build: until then its old package may still contain the function.

.PARAMETER AssertBackgroundDisabled
    Writes nothing. Fails unless the target reports every function of the build that is not
    HTTP-triggered as disabled, and every HTTP-triggered one as present.

.PARAMETER AssertWaitSeconds
    How long -AssertBackgroundDisabled waits for the target to list the build's functions.

.PARAMETER Force
    The source wins over values set by hand at the target.

.PARAMETER SubscriptionId
    Subscription of both apps. Defaults to the one `az login` selected (CI). Pass it for a local
    run whenever the az default is another subscription.

.PARAMETER ResourceGroup
    Resource group of both apps. Without it the apps are looked up by name in the subscription.

.EXAMPLE
    ./Sync-RoleAppState.ps1 -SourceApp $agentApp -TargetApp $portalApp -Role portal -FunctionsMetadataPath ./publish/functions.metadata

.EXAMPLE
    ./Sync-RoleAppState.ps1 -SourceApp $agentApp -TargetApp $deviceApp -Role device -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]{0,58}[A-Za-z0-9]$')][string]$SourceApp,
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]{0,58}[A-Za-z0-9]$')][string]$TargetApp,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-z]+$')][string]$Role,
    [string]$FunctionsMetadataPath,
    [switch]$RemoveStaleDisabled,
    [switch]$AssertBackgroundDisabled,
    [ValidateRange(0, 900)][int]$AssertWaitSeconds = 120,
    [switch]$Force,
    [ValidatePattern('^[0-9a-fA-F-]{36}$')][string]$SubscriptionId,
    [ValidatePattern('^[A-Za-z0-9._()-]{1,90}$')][string]$ResourceGroup
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$armBase = 'https://management.azure.com'
$apiVersion = '2024-11-01'
$roleSetting = 'BackendRole'
$memoSetting = 'BackendSettingsSyncMemo'
$disabledPattern = '^AzureWebJobs\.(?<fn>.+)\.Disabled$'
# A hyphen cannot be switched off on Linux (app setting names allow none), so a name outside
# this pattern stops the run instead of leaving a background function running at the target.
$fnNamePattern = '^[A-Za-z][A-Za-z0-9_]{0,127}$'
$inActions = $env:GITHUB_ACTIONS -eq 'true'

if ($SourceApp -eq $TargetApp) { throw 'Source and target are the same app.' }
if (($RemoveStaleDisabled -or $AssertBackgroundDisabled) -and -not $FunctionsMetadataPath) {
    throw '-RemoveStaleDisabled and -AssertBackgroundDisabled need -FunctionsMetadataPath.'
}

# Settings each app owns: its host storage, its deployment storage, its role, its switch-off
# entries and the memo. WEBSITE_CLOUD_ROLENAME is on the list because it overrides the role
# name in telemetry: carried over, both apps would report under one name and no query could
# tell them apart.
function Test-OwnedByEachApp([string]$Name) {
    return $Name -eq 'AzureWebJobsStorage' -or $Name -like 'AzureWebJobsStorage__*' -or
        $Name -eq 'DEPLOYMENT_STORAGE_CONNECTION_STRING' -or
        $Name -eq 'WEBSITE_CLOUD_ROLENAME' -or
        $Name -eq $roleSetting -or $Name -eq $memoSetting -or
        $Name -match $disabledPattern
}

function Get-ValueHash([string]$Value) {
    return [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($Value)))
}

function Write-Note([string]$Message) {
    if ($inActions) { Write-Host "::warning title=Backend settings sync::$Message" } else { Write-Warning $Message }
}

# GitHub masks only secrets.* on its own. A line shorter than eight characters is left alone:
# masking `true` or `1` would blank the rest of the job's log.
function Register-Mask($Settings) {
    if (-not $inActions) { return }
    foreach ($value in $Settings.Values) {
        foreach ($line in ($value -split "`r?`n")) {
            if ($line.Length -ge 8) { Write-Host "::add-mask::$($line.Replace('%', '%25'))" }
        }
    }
}

# ---- Azure Resource Manager --------------------------------------------------------------------

$tokenArgs = @('account', 'get-access-token', '--resource', "$armBase/", '--query', 'accessToken', '-o', 'tsv')
if ($SubscriptionId) { $tokenArgs += @('--subscription', $SubscriptionId) }
$token = az @tokenArgs 2>$null
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) {
    throw ('Could not acquire an Azure Resource Manager token. In CI the azure/login step is ' +
        'missing; locally, run `az login` and pass -SubscriptionId.')
}
if ($inActions) { Write-Host "::add-mask::$token" }
$armHeaders = @{ Authorization = "Bearer $token" }

# Returns the response text. On any failure the message carries the operation, the HTTP status
# and ARM's error code -- never the response body or the exception text.
function Invoke-Arm {
    param(
        [Parameter(Mandatory = $true)][string]$Method,
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$What,
        [string]$Body
    )
    # The bearer token goes to Resource Manager only: a resource path, or a nextLink it issued.
    $uri = if ($Path.StartsWith('/')) { "$armBase$Path`?api-version=$apiVersion" }
        elseif ($Path.StartsWith("$armBase/", [System.StringComparison]::OrdinalIgnoreCase)) { $Path }
        else { throw "$What failed: not a Resource Manager address." }
    $request = @{
        Uri                = $uri
        Method             = $Method
        Headers            = $armHeaders
        SkipHttpErrorCheck = $true
        TimeoutSec         = 120
    }
    if ($Body) {
        $request.Body = [System.Text.Encoding]::UTF8.GetBytes($Body)
        $request.ContentType = 'application/json'
    }
    try {
        $response = Invoke-WebRequest @request
    } catch {
        throw "$What failed: no HTTP response ($($_.Exception.GetType().Name))."
    }
    if ($response.StatusCode -lt 200 -or $response.StatusCode -ge 300) {
        $code = ''
        try {
            $document = [System.Text.Json.JsonDocument]::Parse([string]$response.Content)
            try {
                $errorElement = [System.Text.Json.JsonElement]::new()
                $codeElement = [System.Text.Json.JsonElement]::new()
                if ($document.RootElement.TryGetProperty('error', [ref]$errorElement) -and
                    $errorElement.TryGetProperty('code', [ref]$codeElement)) {
                    $code = " ($($codeElement.GetString()))"
                }
            } finally { $document.Dispose() }
        } catch { $code = '' }
        throw "$What failed with HTTP $([int]$response.StatusCode)$code."
    }
    return [string]$response.Content
}

function Resolve-SiteId([string]$Name) {
    if ($SubscriptionId -and $ResourceGroup) {
        return "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup/providers/Microsoft.Web/sites/$Name"
    }
    $listArgs = @('resource', 'list', '--resource-type', 'Microsoft.Web/sites', '--name', $Name, '--query', '[].id', '-o', 'tsv')
    if ($SubscriptionId) { $listArgs += @('--subscription', $SubscriptionId) }
    if ($ResourceGroup) { $listArgs += @('--resource-group', $ResourceGroup) }
    $ids = @(az @listArgs 2>$null | Where-Object { $_ })
    if ($LASTEXITCODE -ne 0 -or $ids.Count -ne 1) {
        throw "Expected exactly one Function App named '$Name' in the subscription, found $($ids.Count)."
    }
    return $ids[0]
}

# Name -> value, read with System.Text.Json so that every value stays the exact string ARM holds.
function Read-AppSettings([string]$SiteId, [string]$AppName) {
    $json = Invoke-Arm -Method Post -Path "$SiteId/config/appsettings/list" -What "Reading the app settings of $AppName"
    $settings = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $document = [System.Text.Json.JsonDocument]::Parse($json)
    try {
        $properties = [System.Text.Json.JsonElement]::new()
        if (-not $document.RootElement.TryGetProperty('properties', [ref]$properties)) {
            throw "Reading the app settings of $AppName returned no settings object."
        }
        foreach ($property in $properties.EnumerateObject()) {
            $settings[$property.Name] = switch ($property.Value.ValueKind) {
                'String' { $property.Value.GetString() }
                'Null' { '' }
                default { $property.Value.GetRawText() }
            }
        }
    } finally { $document.Dispose() }
    Register-Mask $settings
    return , $settings
}

function Read-Memo([string]$Json) {
    $hashes = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    if ([string]::IsNullOrWhiteSpace($Json)) { return , $hashes }
    try {
        $document = [System.Text.Json.JsonDocument]::Parse($Json)
        try {
            foreach ($property in $document.RootElement.GetProperty('hashes').EnumerateObject()) {
                $hashes[$property.Name] = $property.Value.GetString()
            }
        } finally { $document.Dispose() }
    } catch {
        $hashes.Clear()
        Write-Note "The sync memo of $TargetApp is unreadable. Every value that differs from $SourceApp counts as set by hand until a run with force."
    }
    return , $hashes
}

function ConvertTo-MemoJson($Hashes) {
    $ordered = [ordered]@{}
    foreach ($name in ($Hashes.Keys | Sort-Object)) { $ordered[$name] = $Hashes[$name] }
    return ([ordered]@{ v = 1; hashes = $ordered } | ConvertTo-Json -Depth 3 -Compress)
}

function Read-Cors([string]$SiteId, [string]$AppName) {
    $web = Invoke-Arm -Method Get -Path "$SiteId/config/web" -What "Reading the CORS list of $AppName" | ConvertFrom-Json
    $cors = if ($web.properties.PSObject.Properties['cors']) { $web.properties.cors } else { $null }
    $origins = @()
    $credentials = $false
    if ($cors) {
        if ($cors.PSObject.Properties['allowedOrigins'] -and $cors.allowedOrigins) { $origins = @($cors.allowedOrigins) }
        if ($cors.PSObject.Properties['supportCredentials']) { $credentials = [bool]$cors.supportCredentials }
    }
    return [pscustomobject]@{ Origins = @($origins | Sort-Object -Unique); Credentials = $credentials }
}

# ---- The build's functions ---------------------------------------------------------------------

$allFunctions = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
$background = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
if ($FunctionsMetadataPath) {
    if (-not (Test-Path -LiteralPath $FunctionsMetadataPath -PathType Leaf)) {
        throw "functions.metadata not found at '$FunctionsMetadataPath'."
    }
    $functions = @(Get-Content -LiteralPath $FunctionsMetadataPath -Raw | ConvertFrom-Json)
    if ($functions.Count -eq 0) { throw 'functions.metadata lists no function: refusing to derive the switch-off list from it.' }
    foreach ($fn in $functions) {
        $name = [string]$fn.name
        if ($name -notmatch $fnNamePattern) {
            throw "Function name '$name' cannot be switched off by an app setting (letters, digits and underscores only)."
        }
        $triggers = @($fn.bindings | Where-Object { [string]$_.type -like '*Trigger' })
        if ($triggers.Count -ne 1) { throw "Function '$name' has $($triggers.Count) trigger bindings; expected exactly one." }
        if (-not $allFunctions.Add($name)) { throw "Function '$name' is listed twice in functions.metadata." }
        if ([string]$triggers[0].type -ne 'httpTrigger') { [void]$background.Add($name) }
    }
}

# ---- Read both apps and check the safeguards ---------------------------------------------------

$sourceId = Resolve-SiteId $SourceApp
$targetId = Resolve-SiteId $TargetApp

if ($AssertBackgroundDisabled) {
    # The platform lists a package's functions a moment after it accepted the package.
    $deadline = [DateTime]::UtcNow.AddSeconds($AssertWaitSeconds)
    while ($true) {
        $state = @{}
        $next = "$targetId/functions"
        while ($next) {
            $page = Invoke-Arm -Method Get -Path $next -What "Listing the functions of $TargetApp" | ConvertFrom-Json
            foreach ($entry in @($page.value)) {
                $disabled = $entry.properties.PSObject.Properties['isDisabled']
                $state[([string]$entry.name -split '/')[-1]] = [bool]($disabled -and $disabled.Value)
            }
            $next = if ($page.PSObject.Properties['nextLink']) { [string]$page.nextLink } else { $null }
        }
        $missing = @($allFunctions | Where-Object { -not $state.ContainsKey($_) } | Sort-Object)
        $running = @($background | Where-Object { $state.ContainsKey($_) -and -not $state[$_] })
        if ($missing.Count -eq 0 -and $running.Count -eq 0) { break }
        if ([DateTime]::UtcNow -ge $deadline) {
            if ($running.Count -gt 0) { throw "$TargetApp reports $($running.Count) background function(s) as enabled: $($running -join ', ')" }
            throw "$TargetApp does not list $($missing.Count) function(s) of the build: $($missing -join ', ')"
        }
        Write-Host "Waiting for ${TargetApp}: $($missing.Count) function(s) not listed yet, $($running.Count) background function(s) reported as enabled"
        Start-Sleep -Seconds 10
    }
    Write-Host "$TargetApp lists all $($allFunctions.Count) functions of the build and reports all $($background.Count) background functions as disabled."
    return
}

$source = Read-AppSettings $sourceId $SourceApp
$target = Read-AppSettings $targetId $TargetApp

if (-not $target.ContainsKey($roleSetting) -or $target[$roleSetting] -cne $Role) {
    throw "$TargetApp does not carry $roleSetting=$Role. Refusing to write: only an app that is bound to that role is a sync target."
}
if ($source.ContainsKey($roleSetting) -and $source[$roleSetting]) {
    throw "$SourceApp carries a $roleSetting. The settings source must be the app without a role."
}
$sourceSwitchedOff = @($source.Keys | Where-Object { $_ -match $disabledPattern -and $source[$_] -in @('true', '1') } | Sort-Object)
if ($sourceSwitchedOff.Count -gt 0) {
    throw "$SourceApp has switched-off functions ($($sourceSwitchedOff -join ', ')). Background work would run nowhere: remove the entries there first."
}
foreach ($app in @(@{ Name = $SourceApp; Settings = $source }, @{ Name = $TargetApp; Settings = $target })) {
    if ($app.Settings.ContainsKey('WEBSITE_CLOUD_ROLENAME')) {
        Write-Note "$($app.Name) sets WEBSITE_CLOUD_ROLENAME, which overrides its role name in telemetry. It is never carried over."
    }
}

# ---- Decide every setting ----------------------------------------------------------------------

$memo = Read-Memo $(if ($target.ContainsKey($memoSetting)) { $target[$memoSetting] } else { '' })
$desired = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::OrdinalIgnoreCase)
$newMemo = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::OrdinalIgnoreCase)
$added = [System.Collections.Generic.List[string]]::new()
$updated = [System.Collections.Generic.List[string]]::new()
$removed = [System.Collections.Generic.List[string]]::new()
$kept = [System.Collections.Generic.List[string]]::new()
$forced = [System.Collections.Generic.List[string]]::new()

# What the target owns stays exactly as it is; the memo is rebuilt below.
foreach ($name in $target.Keys) {
    if ((Test-OwnedByEachApp $name) -and $name -ne $memoSetting) { $desired[$name] = $target[$name] }
}

$names = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($name in @($source.Keys) + @($target.Keys) + @($memo.Keys)) {
    if (-not (Test-OwnedByEachApp $name)) { [void]$names.Add($name) }
}

foreach ($name in $names) {
    $inSource = $source.ContainsKey($name)
    $inTarget = $target.ContainsKey($name)
    $sourceHash = if ($inSource) { Get-ValueHash $source[$name] } else { $null }
    $targetHash = if ($inTarget) { Get-ValueHash $target[$name] } else { $null }
    $lastWritten = if ($memo.ContainsKey($name)) { $memo[$name] } else { $null }

    if (-not $inTarget) {
        # Nothing at the target to protect. Gone on both sides: the memo entry lapses.
        if ($inSource) { $desired[$name] = $source[$name]; $newMemo[$name] = $sourceHash; $added.Add($name) }
    } elseif ($lastWritten -and $targetHash -eq $lastWritten) {
        # The target still holds what this script wrote: the source decides.
        if ($inSource) {
            $desired[$name] = $source[$name]; $newMemo[$name] = $sourceHash
            if ($sourceHash -ne $targetHash) { $updated.Add($name) }
        } else { $removed.Add($name) }
    } elseif ($inSource -and $sourceHash -eq $targetHash) {
        # Same value on both sides, written by someone else: adopt it.
        $desired[$name] = $target[$name]; $newMemo[$name] = $sourceHash
    } elseif ($Force) {
        if ($inSource) { $desired[$name] = $source[$name]; $newMemo[$name] = $sourceHash; $updated.Add($name) }
        else { $removed.Add($name) }
        $forced.Add($name)
    } else {
        # Set by hand at the target. The memo entry stays, so the next run reports it again.
        $desired[$name] = $target[$name]
        if ($lastWritten) { $newMemo[$name] = $lastWritten }
        $kept.Add($name)
    }
}

# ---- Switch-off entries ------------------------------------------------------------------------

$newlyDisabled = [System.Collections.Generic.List[string]]::new()
$staleRemoved = [System.Collections.Generic.List[string]]::new()
$staleLeft = [System.Collections.Generic.List[string]]::new()
$httpSwitchedOff = [System.Collections.Generic.List[string]]::new()
if ($FunctionsMetadataPath) {
    foreach ($fn in $background) {
        $entry = "AzureWebJobs.$fn.Disabled"
        if (-not $target.ContainsKey($entry) -or $target[$entry] -cne 'true') { $newlyDisabled.Add($fn) }
        $desired[$entry] = 'true'
    }
    foreach ($entry in @($target.Keys | Where-Object { $_ -match $disabledPattern })) {
        $fn = [regex]::Match($entry, $disabledPattern, 'IgnoreCase').Groups['fn'].Value
        if ($background.Contains($fn)) { continue }
        if ($allFunctions.Contains($fn)) { $httpSwitchedOff.Add($fn) }   # an operator's switch: stays
        elseif ($RemoveStaleDisabled) { [void]$desired.Remove($entry); $staleRemoved.Add($fn) }
        else { $staleLeft.Add($fn) }
    }
}

$desired[$memoSetting] = ConvertTo-MemoJson $newMemo

# ---- Write once, then read back ----------------------------------------------------------------

$settingsDiffer = $desired.Count -ne $target.Count
if (-not $settingsDiffer) {
    foreach ($name in $desired.Keys) {
        if (-not $target.ContainsKey($name) -or $target[$name] -cne $desired[$name]) { $settingsDiffer = $true; break }
    }
}

Write-Host "Settings sync $SourceApp -> $TargetApp (role $Role)$(if ($Force) { ', forced' })"
Write-Host "  source: $($source.Count) settings, $(@($source.Keys | Where-Object { -not (Test-OwnedByEachApp $_) }).Count) of them carried over"
foreach ($group in @(
        @{ Label = '  + added'; Names = $added }, @{ Label = '  ~ updated'; Names = $updated },
        @{ Label = '  - removed'; Names = $removed }, @{ Label = '  ! of these, set by hand at the target and overridden by force'; Names = $forced },
        @{ Label = '  = KEPT, set by hand at the target'; Names = $kept })) {
    if ($group.Names.Count -gt 0) { Write-Host "$($group.Label): $(($group.Names | Sort-Object) -join ', ')" }
}
if ($FunctionsMetadataPath) {
    Write-Host "  build: $($allFunctions.Count) functions, $($background.Count) of them background (switched off at the target)"
    if ($newlyDisabled.Count -gt 0) { Write-Host "  + switched off: $($newlyDisabled -join ', ')" }
    if ($staleRemoved.Count -gt 0) { Write-Host "  - stale switch-off entries removed: $($staleRemoved -join ', ')" }
    if ($staleLeft.Count -gt 0) { Write-Host "  stale switch-off entries left for the run after the deploy: $($staleLeft -join ', ')" }
    if ($httpSwitchedOff.Count -gt 0) { Write-Host "  HTTP functions switched off by hand at the target, left alone: $($httpSwitchedOff -join ', ')" }
}
foreach ($name in ($kept | Sort-Object)) {
    Write-Note "$TargetApp keeps its own value of $name (set by hand there). Remove it at $TargetApp or run the sync with force to take the value of $SourceApp."
}

$settingsWritten = $false
if (-not $settingsDiffer) {
    Write-Host '  app settings: already in line, nothing written'
} elseif ($PSCmdlet.ShouldProcess($TargetApp, "write $($desired.Count) app settings in one request")) {
    $ordered = [ordered]@{}
    foreach ($name in ($desired.Keys | Sort-Object)) { $ordered[$name] = $desired[$name] }
    $body = [ordered]@{ properties = $ordered } | ConvertTo-Json -Depth 3 -Compress
    [void](Invoke-Arm -Method Put -Path "$targetId/config/appsettings" -What "Writing the app settings of $TargetApp" -Body $body)
    $settingsWritten = $true

    $readBack = Read-AppSettings $targetId $TargetApp
    $wrong = @($desired.Keys | Where-Object { -not $readBack.ContainsKey($_) -or (Get-ValueHash $readBack[$_]) -ne (Get-ValueHash $desired[$_]) } | Sort-Object)
    $extra = @($readBack.Keys | Where-Object { -not $desired.ContainsKey($_) } | Sort-Object)
    if ($wrong.Count -gt 0 -or $extra.Count -gt 0) {
        $findings = @(
            if ($wrong.Count -gt 0) { "differing: $($wrong -join ', ')" }
            if ($extra.Count -gt 0) { "unexpected: $($extra -join ', ')" }
        ) -join '; '
        throw "$TargetApp does not hold what was written ($findings)."
    }
    Write-Host "  app settings: $($desired.Count) written in one request and read back"
}

$sourceCors = Read-Cors $sourceId $SourceApp
$targetCors = Read-Cors $targetId $TargetApp
$corsDiffers = $sourceCors.Credentials -ne $targetCors.Credentials -or
    (($sourceCors.Origins -join "`n") -ne ($targetCors.Origins -join "`n"))
$corsWritten = $false
if (-not $corsDiffers) {
    Write-Host "  CORS: already in line ($($sourceCors.Origins.Count) origins)"
} elseif ($PSCmdlet.ShouldProcess($TargetApp, "set the CORS list ($($sourceCors.Origins.Count) origins)")) {
    $corsBody = @{ properties = @{ cors = @{ allowedOrigins = @($sourceCors.Origins); supportCredentials = $sourceCors.Credentials } } } |
        ConvertTo-Json -Depth 5 -Compress
    [void](Invoke-Arm -Method Patch -Path "$targetId/config/web" -What "Writing the CORS list of $TargetApp" -Body $corsBody)
    $corsWritten = $true
    $check = Read-Cors $targetId $TargetApp
    if ($check.Credentials -ne $sourceCors.Credentials -or (($check.Origins -join "`n") -ne ($sourceCors.Origins -join "`n"))) {
        throw "$TargetApp does not hold the CORS list that was written."
    }
    Write-Host "  CORS: $($sourceCors.Origins.Count) origins written and read back"
}

if ($env:GITHUB_STEP_SUMMARY) {
    $settingsCell = if ($settingsWritten) { "written ($($added.Count) added, $($updated.Count) updated, $($removed.Count) removed)" }
        elseif ($settingsDiffer) { 'would be written (dry run)' } else { 'in line' }
    $corsCell = if ($corsWritten) { 'written' } elseif ($corsDiffers) { 'would be written (dry run)' } else { 'in line' }
    $backgroundCell = if ($FunctionsMetadataPath) { [string]$background.Count } else { 'not checked (no build)' }
    $keptCell = if ($kept.Count -gt 0) { ($kept | Sort-Object) -join ', ' } else { 'none' }
    @(
        "### Settings sync: $SourceApp -> $TargetApp"
        ''
        '| | |'
        '|---|---|'
        "| App settings | $settingsCell |"
        "| CORS | $corsCell |"
        "| Background functions switched off | $backgroundCell |"
        "| Kept, set by hand at the target | $keptCell |"
    ) -join "`n" | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Encoding utf8 -Append
}
