# Pester tests (Pester 5+) for the manual cleanup tool Uninstall-AutopilotMonitor.ps1.
#
# The script has no entry guard: each case runs it whole, with $env:ProgramData pointed
# at $TestDrive and the Task Scheduler mocked, so no real task or folder is touched. What
# is verified is the ORDER: the agent folder is protected and holds the command path of
# the SYSTEM boot task, so it may only go once the scheduler itself reports the task gone.
#
# Run under Windows PowerShell 5.1 to match the IME runtime:
#   powershell.exe -NoProfile -Command "& { $c = New-PesterConfiguration; $c.Run.Path = 'scripts\Bootstrap'; $c.Output.Verbosity = 'Detailed'; Invoke-Pester -Configuration $c }"
#
# This file MUST remain pure ASCII (PS 5.1 reads BOM-less files as ANSI).

BeforeAll {
    $script:uninstallPath = Join-Path $PSScriptRoot 'Uninstall-AutopilotMonitor.ps1'

    # Stand-in for New-Object -ComObject 'Schedule.Service'. GetTask answers from
    # $global:AmFakeTask: 'present' returns the task, 'denied' fails with E_ACCESSDENIED,
    # anything else with ERROR_FILE_NOT_FOUND, the scheduler's own 'not found'. Global,
    # because the script under test runs in a scope of its own.
    function New-FakeScheduler {
        $folder = [pscustomobject]@{}
        $folder | Add-Member -MemberType ScriptMethod -Name GetTask -Value {
            param($name)
            if ($global:AmFakeTask -eq 'present') { return [pscustomobject]@{ Name = $name } }
            if ($global:AmFakeTask -eq 'denied') { throw [System.UnauthorizedAccessException]::new('Access is denied.') }
            throw [System.IO.FileNotFoundException]::new('The system cannot find the file specified.')
        }
        $scheduler = [pscustomobject]@{ Folder = $folder }
        $scheduler | Add-Member -MemberType ScriptMethod -Name Connect -Value { }
        $scheduler | Add-Member -MemberType ScriptMethod -Name GetFolder -Value { param($path) $this.Folder }
        return $scheduler
    }
}

Describe 'Uninstall-AutopilotMonitor.ps1' {
    BeforeEach {
        $script:savedProgramData = $env:ProgramData
        $env:ProgramData = Join-Path $TestDrive ('pd-' + [guid]::NewGuid().ToString('N'))
        $script:agentBase = Join-Path $env:ProgramData 'AutopilotMonitor'
        $script:agentExe = Join-Path $script:agentBase 'Agent\AutopilotMonitor.Agent.exe'
        New-Item -ItemType Directory -Path (Split-Path $script:agentExe) -Force | Out-Null
        Set-Content -LiteralPath $script:agentExe -Value 'x'

        $global:AmFakeTask = 'present'
        Mock New-Object { New-FakeScheduler } -ParameterFilter { $ComObject -eq 'Schedule.Service' }
        # Answers like Get-ScheduledTask -ErrorAction SilentlyContinue: the task, or nothing.
        Mock Get-ScheduledTask { if ($global:AmFakeTask -eq 'present') { [pscustomobject]@{ TaskName = 'AutopilotMonitor-Agent' } } }
        Mock Stop-ScheduledTask { }
        Mock Unregister-ScheduledTask { $global:AmFakeTask = 'absent' }
        Mock Start-Sleep { }
        Mock Write-Host { }
    }

    AfterEach {
        $env:ProgramData = $script:savedProgramData
        Remove-Variable -Name AmFakeTask -Scope Global -ErrorAction SilentlyContinue
    }

    It 'deletes the agent folder when the task is already gone' {
        $global:AmFakeTask = 'absent'

        & $script:uninstallPath

        Test-Path -LiteralPath $script:agentBase | Should -BeFalse
        Should -Invoke Unregister-ScheduledTask -Times 0 -Exactly
        Should -Invoke Write-Host -ParameterFilter { "$Object" -like '*has been removed*' } -Times 1 -Exactly
    }

    It 'deletes the agent folder once the task is unregistered' {
        & $script:uninstallPath

        Test-Path -LiteralPath $script:agentBase | Should -BeFalse
        Should -Invoke Unregister-ScheduledTask -Times 1 -Exactly
        Should -Invoke Write-Host -ParameterFilter { "$Object" -like '*has been removed*' } -Times 1 -Exactly
    }

    It 'keeps the agent folder when unregistering fails' {
        Mock Unregister-ScheduledTask { throw 'Access is denied.' }

        & $script:uninstallPath

        Test-Path -LiteralPath $script:agentExe | Should -BeTrue
        Should -Invoke Write-Host -ParameterFilter { "$Object" -like '*Agent folder kept*' } -Times 1 -Exactly
        Should -Invoke Write-Host -ParameterFilter { "$Object" -like '*has been removed*' } -Times 0 -Exactly
    }

    # In the next two cases Get-ScheduledTask returns nothing, exactly as for a missing task.
    It 'keeps the agent folder when the Task Scheduler cannot be reached' {
        $global:AmFakeTask = 'unreachable'
        Mock New-Object { throw 'The RPC server is unavailable.' } -ParameterFilter { $ComObject -eq 'Schedule.Service' }

        & $script:uninstallPath

        Test-Path -LiteralPath $script:agentExe | Should -BeTrue
        Should -Invoke Write-Host -ParameterFilter { "$Object" -like '*has been removed*' } -Times 0 -Exactly
    }

    It 'keeps the agent folder when the task lookup is denied' {
        $global:AmFakeTask = 'denied'
        Mock Unregister-ScheduledTask { throw 'Access is denied.' }

        & $script:uninstallPath

        Test-Path -LiteralPath $script:agentExe | Should -BeTrue
        Should -Invoke Write-Host -ParameterFilter { "$Object" -like '*has been removed*' } -Times 0 -Exactly
    }
}
