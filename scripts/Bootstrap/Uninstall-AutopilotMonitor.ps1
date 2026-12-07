<#
.SYNOPSIS
    Cleanup script to manually remove the Autopilot Monitor agent.

.DESCRIPTION
    This script removes all traces of the Autopilot Monitor agent:
    - Stops and removes the Scheduled Task
    - Deletes C:\ProgramData\AutopilotMonitor folder, but only once the Task Scheduler
      reports the task as gone: the folder is protected and holds the command path of
      the SYSTEM boot task, so it stays as long as the task might still exist
    - Deletes C:\ProgramData\AutopilotMonitor-Loader-* folders that a failed loader run kept

    Normally the agent self-destructs after enrollment completion.
    Use this script only for manual cleanup or troubleshooting.

.EXAMPLE
    .\Uninstall-AutopilotMonitor.ps1

.NOTES
    - Requires Administrator privileges
    - Safe to run multiple times
    - Keeps HKLM\SOFTWARE\AutopilotMonitor\Deployed: the bootstrap reads it and never
      installs the agent on this device again
#>

[CmdletBinding()]
param()

$TaskName = "AutopilotMonitor-Agent"
$AgentBasePath = "$env:ProgramData\AutopilotMonitor"

# Gone only on the Task Scheduler's own 'not found' (0x80070002). A found task, an unreachable
# service or any other error counts as present: Get-ScheduledTask returns nothing for all of them.
function Test-TaskGone {
    param([string]$Name)
    try {
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        $root = $scheduler.GetFolder('\')
    }
    catch { return $false }
    try {
        $null = $root.GetTask($Name)
        return $false
    }
    catch {
        return ($_.Exception.GetBaseException().HResult -eq 0x80070002)
    }
}

Write-Host "===== Autopilot Monitor Cleanup Started =====" -ForegroundColor Cyan

# Stop and remove Scheduled Task
$taskGone = Test-TaskGone $TaskName
if ($taskGone) {
    Write-Host "  [SKIP] Scheduled Task not found (already removed)" -ForegroundColor Gray
}
else {
    Write-Host "Stopping Scheduled Task..." -ForegroundColor Yellow
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue

    Write-Host "Removing Scheduled Task..." -ForegroundColor Yellow
    $unregisterError = $null
    try {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction Stop
    }
    catch {
        $unregisterError = $_.Exception.Message
    }

    $taskGone = Test-TaskGone $TaskName
    if ($taskGone) {
        Write-Host "  [OK] Scheduled Task removed" -ForegroundColor Green
    }
    elseif ($unregisterError) {
        Write-Host "  [FAIL] Error removing Scheduled Task: $unregisterError" -ForegroundColor Red
    }
    else {
        Write-Host "  [FAIL] Scheduled Task could not be confirmed as removed" -ForegroundColor Red
    }
}
$complete = $taskGone

# Delete agent folder, only once the task is gone
try {
    if (-not $taskGone) {
        Write-Host "  [FAIL] Agent folder kept while the Scheduled Task may still exist: $AgentBasePath" -ForegroundColor Red
        Write-Host "  [INFO] Remove the Scheduled Task '$TaskName', then run this script again." -ForegroundColor Yellow
    }
    elseif (Test-Path $AgentBasePath) {
        Write-Host "Deleting agent folder: $AgentBasePath" -ForegroundColor Yellow

        # Wait a moment to ensure agent has stopped
        Start-Sleep -Seconds 2

        Remove-Item -Path $AgentBasePath -Recurse -Force -ErrorAction Stop
        Write-Host "  [OK] Agent folder deleted" -ForegroundColor Green
    }
    else {
        Write-Host "  [SKIP] Agent folder not found (already removed)" -ForegroundColor Gray
    }
}
catch {
    $complete = $false
    Write-Host "  [FAIL] Error deleting folder: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "  [INFO] You may need to manually delete: $AgentBasePath" -ForegroundColor Yellow
}

# Delete loader run folders kept by failed runs
foreach ($runFolder in @(Get-ChildItem -Path $env:ProgramData -Directory -Filter 'AutopilotMonitor-Loader-*' -ErrorAction SilentlyContinue)) {
    try {
        Remove-Item -LiteralPath $runFolder.FullName -Recurse -Force -ErrorAction Stop
        Write-Host "  [OK] Loader run folder deleted: $($runFolder.FullName)" -ForegroundColor Green
    }
    catch {
        $complete = $false
        Write-Host "  [FAIL] Error deleting $($runFolder.FullName): $($_.Exception.Message)" -ForegroundColor Red
    }
}

Write-Host ""
Write-Host "===== Cleanup Completed =====" -ForegroundColor Cyan
if ($complete) {
    Write-Host "Autopilot Monitor agent has been removed from this device." -ForegroundColor Green
}
else {
    Write-Host "Autopilot Monitor agent was not completely removed: see the [FAIL] lines above." -ForegroundColor Red
}
Write-Host ""
