using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Queue;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The <c>maintenance-trigger</c> queue function (D-460): a request runs under the run id its 202 named, a message from
/// before the catalog (no run id, no selection) runs every task, and a message that cannot be read runs nothing — none of
/// them throws, so the host never delivers a run twice.
/// </summary>
public class MaintenanceTriggerQueueFunctionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

    private static (MaintenanceRunHarness Harness, MaintenanceTriggerQueueFunction Function) Rig()
    {
        var h = new MaintenanceRunHarness(Now);
        var runner = h.Runner(h.Fake("first", MaintenanceCadence.EveryRun), h.Fake("second", MaintenanceCadence.OnRequest));
        return (h, new MaintenanceTriggerQueueFunction(runner, NullLogger<MaintenanceTriggerQueueFunction>.Instance));
    }

    private static QueueMessage Message(string body) => QueuesModelFactory.QueueMessage(
        messageId: "msg-" + Guid.NewGuid().ToString("N"),
        popReceipt: "pop-" + Guid.NewGuid().ToString("N"),
        body: new BinaryData(body),
        dequeueCount: 1);

    [Fact]
    public async Task A_request_runs_its_tasks_under_its_run_id()
    {
        var (h, function) = Rig();

        await function.Run(Message(JsonConvert.SerializeObject(new MaintenanceTriggerEnvelope
        {
            RunId = "run-from-202",
            TriggeredBy = "admin@example.com",
            Tasks = new() { "second" },
        })), CancellationToken.None);

        Assert.Equal(new[] { "second" }, h.Ran);
        Assert.Equal("run-from-202", h.State.Tasks["second"].LastRunId);
        Assert.Equal("admin@example.com", h.Completed().UserId);
    }

    [Fact]
    public async Task A_message_from_before_the_catalog_runs_every_task_under_a_fresh_run_id()
    {
        var (h, function) = Rig();

        await function.Run(Message("{\"TriggeredBy\":\"admin@example.com\",\"TargetDate\":null,\"AggregateOnly\":false}"), CancellationToken.None);

        Assert.Equal(new[] { "first", "second" }, h.Ran);
        Assert.Equal(32, h.State.Tasks["first"].LastRunId.Length);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"RunId\":\"run-1\",\"Tasks\":[\"first\"]}")]
    public async Task A_message_that_cannot_be_read_runs_nothing_and_does_not_throw(string body)
    {
        var (h, function) = Rig();

        await function.Run(Message(body), CancellationToken.None);

        Assert.Empty(h.Ran);
        Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.MaintenanceStarted);
    }

    [Fact]
    public async Task A_request_the_lease_turns_away_is_kept_as_the_last_skipped_and_does_not_throw()
    {
        var (h, function) = Rig();
        h.HoldLease();

        await function.Run(Message(JsonConvert.SerializeObject(new MaintenanceTriggerEnvelope
        {
            RunId = "run-late",
            TriggeredBy = "admin@example.com",
        })), CancellationToken.None);

        Assert.Empty(h.Ran);
        Assert.Equal("run-late", h.State.Runs[IMaintenanceTaskStateStore.LastSkipped].RunId);
        Assert.Equal(new[] { MaintenanceRunner.RequestedAll }, h.State.Runs[IMaintenanceTaskStateStore.LastSkipped].Requested.ToArray());
    }
}
