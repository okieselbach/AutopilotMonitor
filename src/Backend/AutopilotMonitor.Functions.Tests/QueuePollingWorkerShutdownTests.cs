using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Queueing;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A handler interrupted by host shutdown leaves its message on the queue for the next run.
/// Worker Information never reaches Application Insights, so the interruption must log a
/// Warning on both dispatch paths, otherwise the interrupted attempt leaves no trace at all.
/// </summary>
public class QueuePollingWorkerShutdownTests
{
    private sealed class Envelope
    {
        public string Id { get; set; } = string.Empty;
    }

    private sealed class BlockingWorker : QueuePollingWorker<Envelope>
    {
        private readonly bool _useHeartbeat;

        public TaskCompletionSource HandlerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingWorker(QueueClient main, QueueClient poison, ILogger logger, bool useHeartbeat)
            : base(main, poison, logger, pollIntervalOverride: TimeSpan.FromMilliseconds(20),
                heartbeatIntervalOverride: TimeSpan.FromMinutes(10))
        {
            _useHeartbeat = useHeartbeat;
        }

        protected override bool UseHeartbeat => _useHeartbeat;

        protected override string DescribeForLog(Envelope envelope) => $"id={envelope.Id}";

        protected override async Task HandleAsync(Envelope envelope, CancellationToken ct)
        {
            HandlerStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_mid_handler_logs_a_warning_and_keeps_the_message(bool useHeartbeat)
    {
        var pending = new Queue<QueueMessage>();
        pending.Enqueue(QueuesModelFactory.QueueMessage(
            messageId: "msg-1", popReceipt: "pop-1",
            body: new BinaryData(JsonConvert.SerializeObject(new Envelope { Id = "env-1" })),
            dequeueCount: 2));

        var main = new Mock<QueueClient>();
        var poison = new Mock<QueueClient>();
        foreach (var queue in new[] { main, poison })
        {
            queue.Setup(q => q.CreateIfNotExistsAsync(It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Response?)null);
        }
        main.Setup(q => q.ReceiveMessagesAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns<int, TimeSpan?, CancellationToken>((_, _, _) =>
            {
                QueueMessage[] batch;
                lock (pending) batch = pending.Count > 0 ? new[] { pending.Dequeue() } : Array.Empty<QueueMessage>();
                return Task.FromResult(Response.FromValue(batch, new Mock<Response>().Object));
            });

        var logger = new Mock<ILogger>();
        var sut = new BlockingWorker(main.Object, poison.Object, logger.Object, useHeartbeat);

        await sut.StartAsync(CancellationToken.None);
        await sut.HandlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await sut.StopAsync(CancellationToken.None);

        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state != null
                && state.ToString()!.Contains("handler interrupted by host shutdown")
                && state.ToString()!.Contains("msg-1")
                && state.ToString()!.Contains("dequeue 2")
                && state.ToString()!.Contains("id=env-1")),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        main.Verify(q => q.DeleteMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        poison.Verify(q => q.SendMessageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(logger.Invocations, i => i.Arguments.OfType<LogLevel>().Any(level => level == LogLevel.Error));
    }
}
