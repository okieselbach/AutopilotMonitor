using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The <c>MaintenanceCompleted</c> report (D-460): its severity, its message, and details that stay valid JSON under the
/// OpsEvents table's 4,096-character cut even for a run of every task in which everything failed.
/// </summary>
public class MaintenanceRunReportTests
{
    private const int OpsEventDetailsCap = 4096;

    private static MaintenanceRunReport Report(
        IReadOnlyList<KeyValuePair<string, string>>? failed = null,
        IReadOnlyList<string>? partial = null,
        IReadOnlyList<string>? requested = null,
        IReadOnlyDictionary<string, long>? steps = null,
        bool escalated = false,
        bool stateUnreadable = false)
    {
        steps ??= new Dictionary<string, long> { ["aggregateMetrics"] = 90000 };
        return new MaintenanceRunReport(
            "run-1", "Timer", requested ?? new[] { MaintenanceRunner.RequestedDue }, 123456, steps,
            new MaintenanceMemoryReport(steps.ToDictionary(s => s.Key, _ => 1900L), steps.ToDictionary(s => s.Key, _ => 1300L), 1740, 2088),
            failed ?? new List<KeyValuePair<string, string>>(), partial ?? new List<string>(), new List<string>(), new List<string>(),
            new List<string> { "embeddedCertExpiry" }, escalated, stateUnreadable);
    }

    [Fact]
    public void A_clean_run_is_info_and_carries_steps_memory_and_the_outcome_lists()
    {
        var report = Report();
        var details = JsonSerializer.Serialize(report.ToDetails());

        Assert.Equal(OpsEventSeverity.Info, report.Severity);
        Assert.Equal("Maintenance completed in 123456ms (triggered by Timer)", report.Headline());
        Assert.Contains("\"stepsMs\":{\"aggregateMetrics\":90000}", details);
        Assert.Contains("\"stepsPeakMb\":{\"aggregateMetrics\":1900}", details);
        Assert.Contains("\"stepsAllocMb\":{\"aggregateMetrics\":1300}", details);
        Assert.Contains("\"gcHeapLimitMb\":1740", details);
        Assert.Contains("\"notDue\":[\"embeddedCertExpiry\"]", details);
        Assert.Contains("\"failed\":{}", details);
        Assert.DoesNotContain("trimmed", details);
    }

    [Theory]
    [InlineData(true, false, false, OpsEventSeverity.Warning)]
    [InlineData(false, true, false, OpsEventSeverity.Warning)]
    [InlineData(false, false, true, OpsEventSeverity.Warning)]
    public void A_failed_or_partial_task_or_unreadable_state_makes_a_warning(bool failed, bool partial, bool unreadable, string expected)
    {
        var report = Report(
            failed: failed ? new[] { new KeyValuePair<string, string>("usageData", "boom") } : null,
            partial: partial ? new[] { "aggregateMetrics" } : null,
            stateUnreadable: unreadable);

        Assert.Equal(expected, report.Severity);
    }

    [Fact]
    public void Three_failures_in_a_row_make_an_error_and_the_message_names_what_did_not_succeed()
    {
        var report = Report(
            failed: new[] { new KeyValuePair<string, string>("usageData", "boom") },
            partial: new[] { "a", "b", "c", "d", "e", "f", "g" },
            escalated: true);

        Assert.Equal(OpsEventSeverity.Error, report.Severity);
        Assert.Equal("Maintenance completed in 123456ms (triggered by Timer) — failed: usageData; partial: a, b, c, d, e and 2 more",
            report.Headline());
        Assert.Contains("\"escalated\":true", JsonSerializer.Serialize(report.ToDetails()));
    }

    [Fact]
    public void The_worst_run_still_fits_the_ops_event_cap_as_valid_json()
    {
        // Every task requested and failed, with the longest messages JSON has to escape character by character.
        var names = MaintenanceTaskNames.All.ToList();
        var message = new string('ü', MaintenanceRunReport.MaxFailureMessageLength + 50);
        var steps = names.Append(MaintenanceRunner.SweepWindowStep).ToDictionary(n => n, _ => 9_999_999L);
        var report = Report(
            failed: names.Select(n => new KeyValuePair<string, string>(n, message)).ToList(),
            requested: names,
            steps: steps,
            escalated: true);

        var details = JsonSerializer.Serialize(report.ToDetails());

        Assert.True(details.Length <= OpsEventDetailsCap, $"{details.Length} characters");
        using var parsed = JsonDocument.Parse(details);
        var root = parsed.RootElement;
        Assert.Equal("run-1", root.GetProperty("runId").GetString());
        Assert.Equal(names.Count, root.GetProperty("failedCount").GetInt32());
        Assert.Equal(names.Count, root.GetProperty("requestedCount").GetInt32());
        Assert.Equal(MaintenanceRunReport.MaxRequestedListed, root.GetProperty("requested").GetArrayLength());
        Assert.Equal(MaintenanceRunReport.MaxFailedListed, root.GetProperty("failed").EnumerateObject().Count());
        Assert.True(root.GetProperty("trimmed").GetBoolean());
        Assert.False(root.TryGetProperty("stepsAllocMb", out _));
    }

    [Fact]
    public void A_long_failure_message_is_clipped_in_the_report()
    {
        var report = Report(failed: new[] { new KeyValuePair<string, string>("usageData", new string('x', 500)) });

        var details = JsonDocument.Parse(JsonSerializer.Serialize(report.ToDetails())).RootElement;

        Assert.Equal(MaintenanceRunReport.MaxFailureMessageLength, details.GetProperty("failed").GetProperty("usageData").GetString()!.Length);
    }
}
