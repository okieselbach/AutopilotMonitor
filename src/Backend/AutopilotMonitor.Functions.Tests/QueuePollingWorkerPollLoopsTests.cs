using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Queueing;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A worker may run several poll loops in one process (<c>PollLoops</c>). Each loop keeps the
/// rule of one message per receive, so N loops hold exactly N messages in work at once: not
/// fewer (the queue falls behind when the app is down to one process) and not more (a message
/// beyond a loop's own would wait invisible with its clock running, audit 2026-09-05 F02).
/// </summary>
public class QueuePollingWorkerPollLoopsTests
{
    /// <summary>Long enough for a loop that should not exist to reach its handler (loops idle 20 ms).</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    private sealed class Envelope
    {
        public int Seq { get; set; }
    }

    /// <summary>Holds every message in its handler until the gate opens and counts how many are held.</summary>
    private sealed class GatedWorker : QueuePollingWorker<Envelope>
    {
        private readonly int? _pollLoops;
        private int _inFlight;
        private int _maxInFlight;

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<int> Handled { get; } = new();
        public int InFlight => Volatile.Read(ref _inFlight);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public GatedWorker(QueueClient main, QueueClient poison, int? pollLoops)
            : base(main, poison, NullLogger.Instance, pollIntervalOverride: TimeSpan.FromMilliseconds(20))
        {
            _pollLoops = pollLoops;
        }

        protected override int PollLoops => _pollLoops ?? base.PollLoops;

        public int ExposedPollLoops => PollLoops;

        public int HandledCount()
        {
            lock (Handled) return Handled.Count;
        }

        protected override async Task HandleAsync(Envelope envelope, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxInFlight))
                   && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen)
            {
            }

            try { await Gate.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref _inFlight); }

            lock (Handled) Handled.Add(envelope.Seq);
        }
    }

    /// <summary>A queue of <paramref name="count"/> messages; records what every receive asked for and every delete.</summary>
    private sealed class FakeQueue
    {
        private readonly Queue<QueueMessage> _pending = new();

        public Mock<QueueClient> Main { get; } = new();
        public Mock<QueueClient> Poison { get; } = new();
        public List<int> RequestedBatchSizes { get; } = new();
        public List<string> DeletedIds { get; } = new();

        public FakeQueue(int count)
        {
            for (var i = 1; i <= count; i++)
            {
                _pending.Enqueue(QueuesModelFactory.QueueMessage(
                    messageId: "msg-" + i,
                    popReceipt: "pop-" + i,
                    body: new BinaryData(JsonConvert.SerializeObject(new Envelope { Seq = i })),
                    dequeueCount: 1));
            }

            foreach (var queue in new[] { Main, Poison })
            {
                queue.Setup(q => q.CreateIfNotExistsAsync(It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((Response?)null);
            }
            Main.Setup(q => q.ReceiveMessagesAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns<int, TimeSpan?, CancellationToken>((max, _, _) =>
                {
                    var batch = new List<QueueMessage>();
                    lock (_pending)
                    {
                        RequestedBatchSizes.Add(max);
                        while (batch.Count < max && _pending.Count > 0)
                            batch.Add(_pending.Dequeue());
                    }
                    return Task.FromResult(Response.FromValue(batch.ToArray(), new Mock<Response>().Object));
                });
            Main.Setup(q => q.DeleteMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>((id, _, _) =>
                {
                    lock (DeletedIds) DeletedIds.Add(id);
                    return Task.FromResult(new Mock<Response>().Object);
                });
        }

        public int ReceiveCount()
        {
            lock (_pending) return RequestedBatchSizes.Count;
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    [Fact]
    public void A_worker_runs_one_poll_loop_unless_it_says_otherwise()
    {
        var sut = new GatedWorker(new Mock<QueueClient>().Object, new Mock<QueueClient>().Object, pollLoops: null);
        Assert.Equal(1, sut.ExposedPollLoops);
    }

    [Theory]
    [InlineData(null, 1)] // the default
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    public async Task N_loops_hold_exactly_N_messages_in_work(int? configured, int expectedAtOnce)
    {
        var total = expectedAtOnce + 3;
        var queue = new FakeQueue(total);
        var sut = new GatedWorker(queue.Main.Object, queue.Poison.Object, configured);

        await sut.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntilAsync(() => sut.InFlight == expectedAtOnce),
                $"expected {expectedAtOnce} messages in work at once, saw {sut.MaxInFlight}");

            // Every loop is held in its handler, so nothing may be received or started now.
            await Task.Delay(Grace);
            Assert.Equal(expectedAtOnce, sut.MaxInFlight);
            Assert.Equal(expectedAtOnce, queue.ReceiveCount());

            sut.Gate.SetResult();
            Assert.True(await WaitUntilAsync(() => sut.HandledCount() == total),
                $"expected {total} handled messages, saw {sut.HandledCount()}");
        }
        finally
        {
            sut.Gate.TrySetResult();
            await sut.StopAsync(CancellationToken.None);
        }

        Assert.Equal(Enumerable.Range(1, total), sut.Handled.OrderBy(seq => seq));
        Assert.Equal(Enumerable.Range(1, total).Select(i => "msg-" + i), queue.DeletedIds.OrderBy(id => int.Parse(id.Substring(4))));
        Assert.All(queue.RequestedBatchSizes, size => Assert.Equal(1, size));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task A_value_below_one_still_runs_one_loop(int configured)
    {
        var queue = new FakeQueue(2);
        var sut = new GatedWorker(queue.Main.Object, queue.Poison.Object, configured);
        sut.Gate.SetResult();

        await sut.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntilAsync(() => sut.HandledCount() == 2),
                $"expected 2 handled messages, saw {sut.HandledCount()}");
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }

        Assert.Equal(1, sut.MaxInFlight);
    }

    /// <summary>Ends message 1 at once when the host stops and message 2 only after a further delay.</summary>
    private sealed class UnevenExitWorker : QueuePollingWorker<Envelope>
    {
        private int _started;

        public List<int> Unwound { get; } = new();
        public int Started => Volatile.Read(ref _started);

        public UnevenExitWorker(QueueClient main, QueueClient poison)
            : base(main, poison, NullLogger.Instance, pollIntervalOverride: TimeSpan.FromMilliseconds(20))
        {
        }

        protected override int PollLoops => 2;

        protected override async Task HandleAsync(Envelope envelope, CancellationToken ct)
        {
            Interlocked.Increment(ref _started);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                if (envelope.Seq == 2)
                    await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);
                lock (Unwound) Unwound.Add(envelope.Seq);
                throw;
            }
        }
    }

    [Fact]
    public async Task Stop_waits_for_the_handler_of_every_loop()
    {
        var queue = new FakeQueue(2);
        var sut = new UnevenExitWorker(queue.Main.Object, queue.Poison.Object);

        await sut.StartAsync(CancellationToken.None);
        Assert.True(await WaitUntilAsync(() => sut.Started == 2), $"expected 2 handlers in work, saw {sut.Started}");
        await sut.StopAsync(CancellationToken.None);

        // Read without waiting: what has not unwound when StopAsync returns, the host no longer waits for.
        int[] unwound;
        lock (sut.Unwound) unwound = sut.Unwound.OrderBy(seq => seq).ToArray();
        Assert.Equal(new[] { 1, 2 }, unwound);
        Assert.Empty(queue.DeletedIds);
    }
}
