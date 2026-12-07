using System;
using System.Diagnostics;
using System.IO;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime;
using AutopilotMonitor.Agent.V2.Core.Security;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Runtime
{
    /// <summary>
    /// Executes the generated cleanup script against REAL scratch trees with a real
    /// powershell.exe — end-to-end replays of the 2026-07-22 incident mechanics that the
    /// string pins in <see cref="CleanupServiceScriptTests"/> cannot prove:
    /// <list type="bullet">
    ///   <item>a locked tree must abort WITHOUT deleting anything (old script force-deleted
    ///     marker + state around the locks and orphaned the binaries),</item>
    ///   <item>a straggler agent process (the incident's second instance) must be found by
    ///     NAME, killed, and the cleanup must then complete — simulated via function
    ///     shadowing, NEVER by launching a renamed executable (EDR isolation, see the test),</item>
    ///   <item>concurrent cleanup scripts must be serialized by the lock file,</item>
    ///   <item>the agent folder must stay in place until the boot task is provably gone, and a
    ///     scheduler that does not answer "not found" must leave every file where it was,</item>
    ///   <item>a restore that fails half-way must never bring the agent back without the
    ///     completion marker.</item>
    /// </list>
    /// Scheduler outcomes, unreadable folders and failed renames are simulated the same way as
    /// the straggler: PowerShell functions shadow the cmdlets, no real task is ever created.
    /// Timings are dialed down via the test-only BuildCleanupScript parameters so each case
    /// runs in seconds. Every test uses GUID-unique process/task/tree names so nothing real
    /// (a dev-box agent, a real Scheduled Task) can ever be touched.
    /// </summary>
    [Collection("SerialThreading")]
    public class CleanupServiceScriptIntegrationTests : IDisposable
    {
        private readonly string _root;
        private readonly string _basePath;
        private readonly string _taskName = $"AmTest-NoSuchTask-{Guid.NewGuid():N}";
        private readonly string _fakeProcessName = $"AmTestAgent{Guid.NewGuid().ToString("N").Substring(0, 8)}";

        public CleanupServiceScriptIntegrationTests()
        {
            _root = Path.Combine(Path.GetTempPath(), $"am-cleanup-it-{Guid.NewGuid():N}");
            _basePath = Path.Combine(_root, "AutopilotMonitor");
            Directory.CreateDirectory(Path.Combine(_basePath, "Agent"));
            Directory.CreateDirectory(Path.Combine(_basePath, "State"));
            Directory.CreateDirectory(Path.Combine(_basePath, "Logs"));
            File.WriteAllText(Path.Combine(_basePath, "Agent", "fake.exe"), "x");
            File.WriteAllText(Path.Combine(_basePath, "State", "enrollment-complete.marker"), "x");
            File.WriteAllText(Path.Combine(_basePath, "Logs", "agent.log"), "x");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private static string LockPath => Path.Combine(Path.GetTempPath(), "AutopilotMonitor-Cleanup.lock");

        private string BuildScript(bool keepLogs = false, int processWaitSeconds = 1)
            => CleanupService.BuildCleanupScript(
                agentProcessName: _fakeProcessName,
                agentBasePath: _basePath,
                keepLogs: keepLogs,
                scheduledTaskName: _taskName,
                rebootOnComplete: false,
                initialDelaySeconds: 0,
                processWaitSeconds: processWaitSeconds,
                renameRetries: 2,
                renameRetryDelaySeconds: 1);

        private string LogPath => Path.Combine(_root, "harness.log");

        private string[] HarnessLog() => File.Exists(LogPath) ? File.ReadAllLines(LogPath) : Array.Empty<string>();

        /// <summary>
        /// Runs the cleanup script dot-sourced behind the given shadow functions. PowerShell
        /// resolves functions before cmdlets, so the script binds to the stubs. The shadows log
        /// to <see cref="LogPath"/> through <c>$global:AmLog</c>; <c>BASE_PATH</c> in a shadow
        /// is replaced with the scratch agent folder.
        /// </summary>
        private void RunHarness(string cleanupScript, params string[] shadows)
        {
            var cleanupScriptPath = Path.Combine(_root, $"cleanup-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(cleanupScriptPath, cleanupScript);
            var harness = $"$global:AmLog = '{LogPath}'\r\n"
                + string.Join("\r\n", shadows).Replace("BASE_PATH", _basePath)
                + $"\r\n. '{cleanupScriptPath}'\r\n";
            RunScript(harness);
        }

        /// <summary>Task cmdlets as loggers: no real task is stopped or unregistered.</summary>
        private const string TaskCmdletShadows = @"
function Stop-ScheduledTask {
    [CmdletBinding()]
    param([string]$TaskName)
    Add-Content -LiteralPath $global:AmLog -Value ('stop-task base=' + (Test-Path -LiteralPath 'BASE_PATH') +
        ' agent=' + (Test-Path -LiteralPath 'BASE_PATH\Agent') + ' state=' + (Test-Path -LiteralPath 'BASE_PATH\State'))
}
function Unregister-ScheduledTask {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string]$TaskName)
    Add-Content -LiteralPath $global:AmLog -Value 'unregister-task'
}";

        /// <summary>
        /// A scheduler that never answers "not found": <c>found</c> returns the task,
        /// <c>denied</c> fails the lookup with E_ACCESSDENIED, <c>unreachable</c> fails the
        /// connection. Get-ScheduledTask answers like the scheduler (a found task or nothing).
        /// </summary>
        private static string SchedulerShadows(string mode) => @"
$global:AmFolder = [pscustomobject]@{}
$global:AmFolder | Add-Member -MemberType ScriptMethod -Name GetTask -Value {
    param($name)
    if ('MODE' -eq 'denied') { throw [System.Runtime.InteropServices.COMException]::new('denied', -2147024891) }
    [pscustomobject]@{ Name = $name }
}
$global:AmScheduler = [pscustomobject]@{}
$global:AmScheduler | Add-Member -MemberType ScriptMethod -Name Connect -Value { }
$global:AmScheduler | Add-Member -MemberType ScriptMethod -Name GetFolder -Value { param($path) $global:AmFolder }
function New-Object {
    [CmdletBinding()]
    param([Parameter(Position = 0)][string]$TypeName, [string]$ComObject, [Parameter(Position = 1)][object[]]$ArgumentList)
    if ($ComObject -ne 'Schedule.Service') { return Microsoft.PowerShell.Utility\New-Object @PSBoundParameters }
    if ('MODE' -eq 'unreachable') { throw [System.Runtime.InteropServices.COMException]::new('unreachable', -2147023174) }
    $global:AmScheduler
}
function Get-ScheduledTask {
    [CmdletBinding()]
    param([string]$TaskName)
    if ('MODE' -eq 'found') { [pscustomobject]@{ TaskName = $TaskName } }
}".Replace("MODE", mode);

        private void AssertTreeIntact()
        {
            Assert.True(File.Exists(Path.Combine(_basePath, "Agent", "fake.exe")), "binaries must stay in place");
            Assert.True(File.Exists(Path.Combine(_basePath, "State", "enrollment-complete.marker")),
                "marker must survive so the next boot retries cleanup");
            Assert.True(File.Exists(Path.Combine(_basePath, "Logs", "agent.log")), "logs must stay in place");
            Assert.Empty(Directory.GetFileSystemEntries(_basePath, "*.del-*"));
            Assert.Empty(Directory.GetFileSystemEntries(_root, "*.del-*"));
            Assert.False(File.Exists(LockPath), "cleanup lock should be released");
        }

        /// <summary>Runs the script synchronously in a real powershell.exe. Returns the script path.</summary>
        private string RunScript(string script)
        {
            var scriptPath = Path.Combine(_root, $"cleanup-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, script);
            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = SystemPaths.PowerShell,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            }))
            {
                Assert.True(proc.WaitForExit(90_000), "cleanup script did not finish within 90s");
            }
            return scriptPath;
        }

        [Fact]
        public void Happy_path_deletes_tree_and_removes_lock_and_script()
        {
            var scriptPath = RunScript(BuildScript());

            Assert.False(Directory.Exists(_basePath), "tree should be fully deleted");
            Assert.Empty(Directory.GetFileSystemEntries(_root, "*.del-*"));
            Assert.False(File.Exists(scriptPath), "script should self-delete");
            Assert.False(File.Exists(LockPath), "cleanup lock should be released");
        }

        [Fact]
        public void Locked_tree_aborts_completely_marker_and_files_survive()
        {
            // The incident regression: with a file locked inside the tree the OLD script
            // deleted everything else (incl. the enrollment-complete marker) and left the
            // binaries orphaned with the task already gone. The hardened script must treat
            // the failed probe-rename as "someone still holds this" and walk away entirely.
            using (File.Open(Path.Combine(_basePath, "Agent", "fake.exe"),
                       FileMode.Open, FileAccess.Read, FileShare.None))
            {
                RunScript(BuildScript());
            }

            AssertTreeIntact();
        }

        [Fact]
        public void Straggler_agent_process_is_waited_on_and_force_killed_via_name_backstop()
        {
            // Incident replay of the second-instance mechanics WITHOUT spawning a process:
            // an earlier version of this test copied powershell.exe under the fake agent name
            // and launched it — textbook MITRE T1036.003 ("Rename Legitimate Utilities"),
            // which Defender for Endpoint answered with a machine ISOLATION on the dev box
            // (see tasks/lessons.md). Instead, a harness script shadows Get-Process /
            // Stop-Process with functions (PowerShell resolves functions before cmdlets, so
            // the dot-sourced cleanup script binds to the stubs): Get-Process reports a live
            // agent-named straggler on every probe; Stop-Process records the kill. This pins
            // the same contract — the script polls by NAME until the deadline, then
            // force-kills by NAME before deleting — with zero EDR-visible behavior.
            var processShadows = @"
$global:AmProbeCount = 0
function Get-Process {
    [CmdletBinding()]
    param([string[]]$Name)
    if ($Name -contains 'FAKE_NAME') {
        $global:AmProbeCount++
        Add-Content -LiteralPath $global:AmLog -Value ('probe ' + $global:AmProbeCount)
        return [pscustomobject]@{ Name = 'FAKE_NAME'; Id = 424242 }
    }
    Microsoft.PowerShell.Management\Get-Process @PSBoundParameters
}
function Stop-Process {
    [CmdletBinding()]
    param([Parameter(ValueFromPipeline = $true)]$InputObject, [switch]$Force)
    process { Add-Content -LiteralPath $global:AmLog -Value ('kill ' + $InputObject.Id + ' force=' + $Force) }
}".Replace("FAKE_NAME", _fakeProcessName);

            RunHarness(BuildScript(processWaitSeconds: 2), processShadows);

            var log = HarnessLog();
            Assert.Contains("kill 424242 force=True", log);
            Assert.True(Array.FindAll(log, l => l.StartsWith("probe")).Length >= 2,
                "script must poll by name in the wait loop AND re-probe for the kill backstop");
            Assert.False(Directory.Exists(_basePath), "after the kill the tree must be fully deleted");
            Assert.Empty(Directory.GetFileSystemEntries(_root, "*.del-*"));
            Assert.False(File.Exists(LockPath));
        }

        [Fact]
        public void Fresh_foreign_lock_backs_off_without_touching_the_tree()
        {
            File.WriteAllText(LockPath, "held by another cleanup");
            try
            {
                var scriptPath = RunScript(BuildScript());

                Assert.True(File.Exists(Path.Combine(_basePath, "Agent", "fake.exe")),
                    "loser script must not touch the tree — the lock holder owns the deletion");
                Assert.True(File.Exists(LockPath), "foreign lock must not be deleted by the loser");
                Assert.False(File.Exists(scriptPath), "loser still self-deletes its script");
            }
            finally
            {
                try { File.Delete(LockPath); } catch { }
            }
        }

        [Fact]
        public void Stale_foreign_lock_is_taken_over_and_cleanup_proceeds()
        {
            File.WriteAllText(LockPath, "crashed cleanup from a previous boot");
            File.SetLastWriteTime(LockPath, DateTime.Now.AddMinutes(-15));

            RunScript(BuildScript());

            Assert.False(Directory.Exists(_basePath), "stale lock must be taken over, cleanup must run");
            Assert.False(File.Exists(LockPath));
        }

        [Fact]
        public void KeepLogs_variant_deletes_everything_except_logs()
        {
            RunScript(BuildScript(keepLogs: true));

            Assert.True(File.Exists(Path.Combine(_basePath, "Logs", "agent.log")), "Logs must survive");
            Assert.False(Directory.Exists(Path.Combine(_basePath, "Agent")));
            Assert.False(Directory.Exists(Path.Combine(_basePath, "State")));
            Assert.Empty(Directory.GetFileSystemEntries(_basePath, "*.del-*"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Base_folder_stays_in_place_until_the_task_is_gone(bool keepLogs)
        {
            // The agent folder carries the protected DACL and holds the boot task's command
            // path. At the moment the task is removed it must still be there, with only its
            // children renamed away. The task name does not exist, so the real scheduler
            // answers "not found" and the cleanup runs to the end.
            RunHarness(BuildScript(keepLogs: keepLogs), TaskCmdletShadows);

            var log = HarnessLog();
            Assert.NotEmpty(log);
            Assert.Equal("stop-task base=True agent=False state=False", log[0]);
            if (keepLogs)
            {
                Assert.True(File.Exists(Path.Combine(_basePath, "Logs", "agent.log")), "Logs must survive");
                Assert.Empty(Directory.GetFileSystemEntries(_basePath, "*.del-*"));
            }
            else
            {
                Assert.False(Directory.Exists(_basePath), "the emptied folder goes once the task is gone");
            }
            Assert.Empty(Directory.GetFileSystemEntries(_root, "*.del-*"));
            Assert.False(File.Exists(LockPath));
        }

        [Theory]
        [InlineData("found", false)]
        [InlineData("denied", false)]
        [InlineData("unreachable", false)]
        [InlineData("denied", true)]
        public void Task_not_provably_gone_deletes_nothing(string schedulerMode, bool keepLogs)
        {
            // Only the scheduler's own "not found" proves the task is gone. A task that is still
            // there, a lookup the scheduler refuses and a scheduler that cannot be reached all
            // look like "nothing returned" to Get-ScheduledTask -ErrorAction SilentlyContinue.
            RunHarness(BuildScript(keepLogs: keepLogs), TaskCmdletShadows, SchedulerShadows(schedulerMode));

            Assert.Contains("unregister-task", HarnessLog());
            AssertTreeIntact();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Unreadable_tree_aborts_before_the_task_is_touched(bool keepLogs)
        {
            // A folder that cannot be listed cannot be probed: nothing is renamed, the task
            // stays, the next boot retries.
            const string unreadable = @"
function Get-ChildItem {
    [CmdletBinding()]
    param([Parameter(Position = 0)][string[]]$Path, [switch]$Force, [string[]]$Exclude)
    throw [System.UnauthorizedAccessException]::new('denied')
}";
            RunHarness(BuildScript(keepLogs: keepLogs), TaskCmdletShadows, unreadable);

            Assert.Empty(HarnessLog());
            AssertTreeIntact();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failed_restore_never_leaves_an_agent_without_its_marker(bool keepLogs)
        {
            // The task is still there, so the probe-renamed children go back, and State cannot.
            // The restore runs in reverse and stops at its first failure, so Agent stays renamed:
            // an agent that started without the completion marker would enroll the device anew.
            const string stateStuck = @"
function Rename-Item {
    [CmdletBinding()]
    param([string]$Path, [string]$LiteralPath, [string]$NewName, [switch]$Force)
    $source = if ($LiteralPath) { $LiteralPath } else { $Path }
    if ((Split-Path -Leaf $source) -like 'State.del-*') { throw [System.IO.IOException]::new('restore fails') }
    Microsoft.PowerShell.Management\Rename-Item @PSBoundParameters
}";
            RunHarness(BuildScript(keepLogs: keepLogs), TaskCmdletShadows, SchedulerShadows("found"), stateStuck);

            Assert.False(File.Exists(Path.Combine(_basePath, "State", "enrollment-complete.marker")), "test premise: State stays renamed");
            Assert.False(Directory.Exists(Path.Combine(_basePath, "Agent")), "no agent may come back without its marker");
            Assert.Single(Directory.GetFiles(_basePath, "enrollment-complete.marker", SearchOption.AllDirectories));
            Assert.Single(Directory.GetFiles(_basePath, "fake.exe", SearchOption.AllDirectories));
            Assert.False(File.Exists(LockPath));
        }
    }
}
