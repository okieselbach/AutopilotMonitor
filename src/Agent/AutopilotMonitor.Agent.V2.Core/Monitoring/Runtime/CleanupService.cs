using System;
using System.Diagnostics;
using System.IO;
using AutopilotMonitor.Agent.V2.Core.Configuration;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;

namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime
{
    /// <summary>
    /// Handles agent cleanup on enrollment completion:
    /// removes the Scheduled Task and deletes all agent files (self-destruct).
    /// </summary>
    public class CleanupService
    {
        private readonly AgentConfiguration _configuration;
        private readonly AgentLogger _logger;

        public CleanupService(AgentConfiguration configuration, AgentLogger logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// Executes full self-destruct: removes scheduled task and deletes all files
        /// </summary>
        public virtual void ExecuteSelfDestruct()
        {
            try
            {
                _logger.Info($"Executing FULL SELF-DESTRUCT (Scheduled Task + Files{(_configuration.RebootOnComplete ? " + Reboot" : "")})");

                var currentProcess = Process.GetCurrentProcess();
                var agentBasePath = Path.GetFullPath(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "AutopilotMonitor"
                ));

                var cleanupScript = BuildCleanupScript(
                    agentProcessName: currentProcess.ProcessName,
                    agentBasePath: agentBasePath,
                    keepLogs: _configuration.KeepLogFile,
                    scheduledTaskName: _configuration.ScheduledTaskName,
                    rebootOnComplete: _configuration.RebootOnComplete);

                // Write cleanup script to temp location (outside of agent folder)
                var tempScriptPath = Path.Combine(Path.GetTempPath(), $"AutopilotMonitor-Cleanup-{Guid.NewGuid()}.ps1");
                File.WriteAllText(tempScriptPath, cleanupScript);
                _logger.Info($"Cleanup script written to {tempScriptPath}");

                // Change CWD to temp so this process no longer holds a reference into
                // the AutopilotMonitor folder tree - Windows won't allow renaming a
                // directory that any process has as its current working directory.
                try { Directory.SetCurrentDirectory(Path.GetTempPath()); } catch { }

                // Launch via cmd /c start so the powershell process is created outside the
                // current Job Object (Scheduled Task job). cmd's 'start' command always
                // creates a new process group that breaks job inheritance, even under SYSTEM.
                var psi = new ProcessStartInfo
                {
                    FileName = SystemPaths.Cmd,
                    // Absolute path to powershell.exe is passed to `start` to prevent PATH hijacking
                    // (the `start` builtin does its own PATH resolution for the target command).
                    Arguments = $"/c start \"\" /b \"{SystemPaths.PowerShell}\" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{tempScriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath()
                };

                Process.Start(psi);
                _logger.Info("Cleanup script launched. Agent will now exit.");
            }
            catch (Exception ex)
            {
                _logger.Error("Error executing self-destruct", ex);
            }
        }

        /// <summary>
        /// Builds the self-deleting cleanup PowerShell script. Extracted (internal static, pure)
        /// so tests can pin the hardened invariants without launching processes.
        /// <para>
        /// LIFE-F7 hardening (incident 2026-07-22 — exe + loaded DLLs orphaned forever):
        /// </para>
        /// <list type="number">
        ///   <item><b>Single-flight lock</b> — the enrollment-complete marker is written BEFORE
        ///     cleanup launches, so any agent start during an in-flight cleanup spawns a SECOND
        ///     cleanup script. Two unsynchronized scripts interleave their rename/delete phases
        ///     and leave partial trees behind. A CreateNew lock file in the SYSTEM temp dir
        ///     serializes them; a stale lock (&gt;10 min) is taken over.</item>
        ///   <item><b>Wait by process NAME, not launcher PID</b> — marker-retry instances,
        ///     self-update restarts and manual runs all load the same images but have PIDs the
        ///     old <c>Wait-Process -Id</c> never saw (and an already-freed PID can be reused by
        ///     an unrelated boot-time process). After the deadline any straggler is force-killed:
        ///     its images are about to be deleted anyway.</item>
        ///   <item><b>Probe-rename the children BEFORE task removal, never delete around a lock</b> —
        ///     renaming every child of the agent folder in place is the lock probe. If one fails,
        ///     something still holds the tree: rename back and abort with task + files + marker
        ///     intact so the next boot retries (file-side symmetry to the LIFE-F6 task-side rule).
        ///     The same happens when the task is not provably gone afterwards. Only renamed
        ///     children are deleted — the old <c>Remove-Item</c>-on-original fallback deleted
        ///     marker + state around locked binaries AFTER the task was gone, converting a
        ///     transient lock into a permanently orphaned exe.</item>
        ///   <item><b>The agent folder never moves while the boot task may exist</b> — it carries
        ///     the protected DACL (<see cref="AgentDirectoryAcl"/>), and ProgramData lets
        ///     every user create folders: a vacated folder would let a standard user put a file at
        ///     the command path of the SYSTEM boot task. The task counts as gone only when the
        ///     Task Scheduler itself answers "not found"; a failed query counts as present. Only
        ///     then is the emptied folder removed, last.</item>
        ///   <item><b>Agent and State are renamed last and restored first</b> — the restore stops
        ///     at its first failure, so a failed restore never leaves an agent that starts without
        ///     the completion marker in State; at worst nothing can start.</item>
        /// </list>
        /// </summary>
        /// <remarks>
        /// The timing parameters exist ONLY so integration tests can replay the incident
        /// scenarios (locked tree, straggler process) in seconds instead of minutes —
        /// production call sites always use the defaults.
        /// </remarks>
        internal static string BuildCleanupScript(
            string agentProcessName,
            string agentBasePath,
            bool keepLogs,
            string scheduledTaskName,
            bool rebootOnComplete,
            int initialDelaySeconds = 2,
            int processWaitSeconds = 60,
            int renameRetries = 10,
            int renameRetryDelaySeconds = 2)
        {
            return $@"
$scriptPath = $MyInvocation.MyCommand.Path

# Gone only on the Task Scheduler's own 'not found' (0x80070002). A found task, an unreachable
# service or any other error counts as present: nothing is deleted on a failed query.
function Test-TaskGone([string]$Name) {{
    try {{
        $scheduler = New-Object -ComObject 'Schedule.Service'
        $scheduler.Connect()
        $root = $scheduler.GetFolder('\')
    }} catch {{ return $false }}
    try {{
        $null = $root.GetTask($Name)
        return $false
    }} catch {{
        return ($_.Exception.GetBaseException().HResult -eq 0x80070002)
    }}
}}

function Rename-WithRetry([string]$Path, [string]$NewName) {{
    for ($i = 1; $i -le {renameRetries}; $i++) {{
        try {{
            Rename-Item -LiteralPath $Path -NewName $NewName -Force -ErrorAction Stop
            return $true
        }} catch {{
            Start-Sleep -Seconds {renameRetryDelaySeconds}
        }}
    }}
    return $false
}}

# Single-flight lock (LIFE-F7 #1): serialize concurrent cleanup scripts. CreateNew is
# atomic; the loser backs off and lets the winner own the deletion.
$lockPath = Join-Path ([System.IO.Path]::GetTempPath()) 'AutopilotMonitor-Cleanup.lock'
$lockStream = $null
try {{
    if (Test-Path $lockPath) {{
        $lockAge = (Get-Date) - (Get-Item $lockPath -ErrorAction Stop).LastWriteTime
        if ($lockAge.TotalMinutes -gt 10) {{ Remove-Item -Path $lockPath -Force -ErrorAction SilentlyContinue }}
    }}
    $lockStream = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
}} catch {{
    Remove-Item -Path $scriptPath -Force -ErrorAction SilentlyContinue
    exit 0
}}

try {{
    # Wait for EVERY agent process to exit, by NAME (LIFE-F7 #2) — covers marker-retry
    # instances, self-update restarts and manual runs, and is immune to PID reuse.
    Start-Sleep -Seconds {initialDelaySeconds}
    $deadline = (Get-Date).AddSeconds({processWaitSeconds})
    while ((Get-Date) -lt $deadline) {{
        if (-not (Get-Process -Name '{agentProcessName}' -ErrorAction SilentlyContinue)) {{ break }}
        Start-Sleep -Seconds 2
    }}
    # Backstop: force-kill stragglers — their images are about to be deleted anyway.
    Get-Process -Name '{agentProcessName}' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1

    # Probe-rename the children in place (LIFE-F7 #3). The agent folder itself never moves while
    # the boot task may exist: it carries the protected DACL, and a vacated folder lets any user
    # create the task's command path. Agent and State go last, State very last, so the reverse
    # restore below never leaves an agent without its completion marker.
    $probeOk = $true
    $items = @()
    try {{
        $items = @(Get-ChildItem -Path '{agentBasePath}' -Force{(keepLogs ? " -Exclude 'Logs'" : "")} -ErrorAction Stop |
            Sort-Object {{ switch ($_.Name) {{ 'Agent' {{ 1 }} 'State' {{ 2 }} default {{ 0 }} }} }})
    }} catch {{
        # Unreadable: abort with everything in place. A missing folder has nothing to probe,
        # and its task has to go all the same.
        $probeOk = -not (Test-Path -LiteralPath '{agentBasePath}')
    }}
    $renamed = @()
    foreach ($item in $items) {{
        # GUID suffix avoids collisions with leftovers of earlier attempts.
        $dest = $item.FullName + '.del-' + [Guid]::NewGuid().ToString('N')
        if (Rename-WithRetry $item.FullName $dest) {{ $renamed += @{{ Original = $item.FullName; Renamed = $dest }} }}
        else {{ $probeOk = $false; break }}
    }}

    # Remove the Scheduled Task only after a complete probe, and delete files only once it is
    # provably gone (LIFE-F6). An orphan task firing against a deleted exe spams Task Scheduler
    # errors every boot forever and, once the files (incl. the enrollment-complete marker) are
    # gone, has no cleanup-retry path.
    $taskGone = $false
    if ($probeOk) {{
        $taskName = '{scheduledTaskName}'
        for ($i = 1; $i -le 5; $i++) {{
            try {{ Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue }} catch {{ }}
            try {{ Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue }} catch {{ }}
            if (Test-TaskGone $taskName) {{ $taskGone = $true; break }}
            Start-Sleep -Seconds 1
        }}
        if (-not $taskGone) {{
            # Fallback: schtasks.exe does not depend on the ScheduledTasks PowerShell module.
            try {{ & '{SystemPaths.Schtasks}' /Delete /TN $taskName /F 2>$null | Out-Null }} catch {{ }}
            $taskGone = Test-TaskGone $taskName
        }}
    }}

    if ($taskGone) {{
        foreach ($entry in $renamed) {{
            Remove-Item -LiteralPath $entry.Renamed -Recurse -Force -ErrorAction SilentlyContinue
        }}
{(keepLogs ? "" : $@"
        # The emptied folder goes last. Non-recursive: it throws instead of deleting anything
        # still inside, and it never prompts.
        try {{ [System.IO.Directory]::Delete('{agentBasePath}') }} catch {{ }}
")}
    }} else {{
        # Probe failed or the task may still exist: restore in reverse and stop at the first
        # failure; task + marker stay for the next-boot retry (the marker makes bootstrap re-run
        # the cleanup).
        for ($i = $renamed.Count - 1; $i -ge 0; $i--) {{
            if (-not (Rename-WithRetry $renamed[$i].Renamed $renamed[$i].Original)) {{ break }}
        }}
    }}
{(rebootOnComplete ? $@"
    # shutdown.exe (NOT Restart-Computer): Restart-Computer has no -Comment parameter and -Delay is
    # only honoured with -Wait, so the previous invocation failed parameter binding and the device
    # silently never rebooted. shutdown.exe /r /t 10 mirrors the standalone reboot path and reboots
    # after a 10 s delay (lets this script finish + the agent exit). Review LIFE-F2.
    & '{SystemPaths.Shutdown}' /r /t 10 /c 'Autopilot enrollment completed - Autopilot Monitor is rebooting'
" : "")}
}} finally {{
    if ($lockStream) {{ $lockStream.Dispose() }}
    Remove-Item -Path $lockPath -Force -ErrorAction SilentlyContinue
    Remove-Item -Path $scriptPath -Force -ErrorAction SilentlyContinue
}}
";
        }

    }
}
