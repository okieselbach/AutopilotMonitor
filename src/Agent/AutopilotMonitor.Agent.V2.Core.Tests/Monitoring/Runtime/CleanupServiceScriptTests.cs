using System;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Runtime;
using AutopilotMonitor.Agent.V2.Core.Security;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Runtime
{
    /// <summary>
    /// Pins the LIFE-F7 hardening invariants of the self-destruct cleanup script
    /// (incident 2026-07-22: a second agent instance held exe + loaded DLLs while the
    /// old script — waiting on the launcher PID only — force-deleted around the locks
    /// AFTER removing the Scheduled Task, orphaning the binaries with no retry path).
    /// These are string-level pins on <see cref="CleanupService.BuildCleanupScript"/>:
    /// weakening any of them silently re-introduces the orphaned-binaries failure mode, or
    /// lets the protected agent folder move while the SYSTEM boot task still points into it.
    /// <see cref="CleanupServiceScriptIntegrationTests"/> runs the same rules for real.
    /// </summary>
    public class CleanupServiceScriptTests
    {
        private const string ProcessName = "AutopilotMonitor.Agent";
        private const string BasePath = @"C:\ProgramData\AutopilotMonitor";
        private const string TaskName = "AutopilotMonitorAgent";

        private static string Script(bool keepLogs = false, bool reboot = false)
            => CleanupService.BuildCleanupScript(ProcessName, BasePath, keepLogs, TaskName, reboot);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Waits_by_process_name_not_launcher_pid(bool keepLogs)
        {
            var script = Script(keepLogs);

            // LIFE-F7 #2: name-based wait covers marker-retry / self-update / manual instances
            // and is immune to PID reuse. Wait-Process -Id saw exactly one PID and nothing else.
            Assert.Contains($"Get-Process -Name '{ProcessName}'", script);
            Assert.DoesNotContain("Wait-Process", script);

            // Backstop: stragglers are force-killed — their images are deleted right after.
            Assert.Contains("Stop-Process -Force", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Never_deletes_the_original_path(bool keepLogs)
        {
            var script = Script(keepLogs);

            // LIFE-F7 #3: deletion happens exclusively on successfully renamed targets
            // ($entry.Renamed). A Remove-Item against the original tree is what deleted
            // marker + state around locked binaries in the incident.
            Assert.DoesNotContain($"Remove-Item -Path '{BasePath}'", script);
            Assert.DoesNotContain($"Remove-Item -LiteralPath '{BasePath}'", script);
            Assert.Contains("Remove-Item -LiteralPath $entry.Renamed -Recurse", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Task_removal_is_gated_on_probe_and_deletion_on_task_gone(bool keepLogs)
        {
            var script = Script(keepLogs);

            // Probe-rename first; only a successful probe reaches task removal, and only a
            // removed task reaches deletion. Every other outcome renames BACK so the next
            // boot retries with task + marker + files intact.
            Assert.Contains("if ($probeOk)", script);
            Assert.Contains("if ($taskGone)", script);
            Assert.Contains("Rename-WithRetry $renamed[$i].Renamed $renamed[$i].Original", script);

            // LIFE-F6 task-removal loop + module-independent fallback stay intact; the
            // fallback runs from System32, never through a PATH lookup.
            Assert.Contains("Unregister-ScheduledTask -TaskName $taskName", script);
            Assert.Contains($"& '{SystemPaths.Schtasks}' /Delete /TN $taskName /F", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Task_counts_as_gone_only_when_the_scheduler_says_not_found(bool keepLogs)
        {
            var script = Script(keepLogs);

            // Get-ScheduledTask -ErrorAction SilentlyContinue returns nothing for a missing task
            // AND for a failed query (access denied, service down), so "nothing returned" is no
            // proof. Only the scheduler's own ERROR_FILE_NOT_FOUND counts as gone.
            Assert.DoesNotContain("Get-ScheduledTask", script);
            Assert.Contains("$root.GetTask($Name)", script);
            Assert.Contains("HResult -eq 0x80070002", script);
            Assert.Contains("if (Test-TaskGone $taskName)", script);
            Assert.Contains("$taskGone = Test-TaskGone $taskName", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Base_folder_is_never_renamed(bool keepLogs)
        {
            var script = Script(keepLogs);

            // The agent folder carries the protected DACL and holds the boot task's command
            // path. Moving it away while the task may exist leaves a gap any user can fill.
            // Only its children are probe-renamed, hidden ones included.
            Assert.DoesNotContain($"Rename-Item -Path '{BasePath}'", script);
            Assert.DoesNotContain($"Rename-Item -LiteralPath '{BasePath}'", script);
            Assert.DoesNotContain($"'{BasePath}.del-", script);
            Assert.Contains($"Get-ChildItem -Path '{BasePath}' -Force", script);
            Assert.Contains("-ErrorAction Stop |", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Agent_and_State_are_renamed_last_and_restored_first(bool keepLogs)
        {
            var script = Script(keepLogs);

            // State (the completion marker) goes very last, the restore runs in reverse and
            // stops at its first failure: an agent never comes back without its marker.
            Assert.Contains("'Agent' { 1 } 'State' { 2 } default { 0 }", script);
            Assert.Contains("for ($i = $renamed.Count - 1; $i -ge 0; $i--)", script);
            Assert.Contains("$renamed[$i].Original)) { break }", script);
        }

        [Fact]
        public void Full_variant_deletes_the_emptied_base_folder_last_and_non_recursively()
        {
            var script = Script(keepLogs: false);

            var deleteChildren = script.IndexOf("Remove-Item -LiteralPath $entry.Renamed", StringComparison.Ordinal);
            var deleteBase = script.IndexOf($"[System.IO.Directory]::Delete('{BasePath}')", StringComparison.Ordinal);
            Assert.True(deleteChildren >= 0 && deleteBase > deleteChildren,
                "the base folder may only go after its renamed children, inside the task-gone branch");
            Assert.True(deleteBase < script.IndexOf("} else {", deleteBase, StringComparison.Ordinal),
                "the base folder delete belongs to the task-gone branch");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Concurrent_cleanup_scripts_are_serialized_by_lock_file(bool keepLogs)
        {
            var script = Script(keepLogs);

            // LIFE-F7 #1: CreateNew is the atomic single-flight gate; the loser exits without
            // touching the tree. Stale locks (>10 min) are taken over.
            Assert.Contains("AutopilotMonitor-Cleanup.lock", script);
            Assert.Contains("[System.IO.FileMode]::CreateNew", script);
            Assert.Contains("$lockAge.TotalMinutes -gt 10", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Rename_targets_carry_a_guid_suffix(bool keepLogs)
        {
            // A fixed '.del' target collides with leftovers of earlier attempts and with a
            // concurrent script's rename — the GUID makes every attempt's target unique.
            Assert.Contains(".del-' + [Guid]::NewGuid().ToString('N')", Script(keepLogs));
        }

        [Fact]
        public void KeepLogs_variant_excludes_logs_directory_and_keeps_the_base_folder()
        {
            var script = Script(keepLogs: true);
            Assert.Contains("-Exclude 'Logs'", script);
            Assert.DoesNotContain("[System.IO.Directory]::Delete(", script);
        }

        [Fact]
        public void Full_variant_probes_every_child_including_logs()
        {
            Assert.DoesNotContain("-Exclude 'Logs'", Script(keepLogs: false));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reboot_flag_controls_shutdown_invocation(bool reboot)
        {
            var script = Script(keepLogs: false, reboot: reboot);
            if (reboot)
                Assert.Contains($"& '{SystemPaths.Shutdown}' /r /t 10", script);
            else
                Assert.DoesNotContain("shutdown.exe", script);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Script_and_lock_are_released_in_finally(bool keepLogs)
        {
            var script = Script(keepLogs);
            Assert.Contains("finally", script);
            Assert.Contains("$lockStream.Dispose()", script);
            Assert.Contains("Remove-Item -Path $scriptPath -Force", script);
        }
    }
}
