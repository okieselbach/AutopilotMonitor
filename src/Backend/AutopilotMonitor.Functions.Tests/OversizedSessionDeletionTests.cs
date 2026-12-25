using System.Collections;
using System.Net;
using System.Runtime.CompilerServices;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit.Abstractions;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>Runs alone: it measures the heap of the process, which tests beside it would change.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class HeapMeasurementCollection
{
    public const string Name = "Heap measurement";
}

/// <summary>
/// The memory a deletion needs must not depend on what a device uploaded. The session here is
/// generated while it is read: Events, Signals and DecisionTransitions each hold several times the
/// allowed memory. Snapshot, worker, preview and retention run with their production code, and the
/// live heap is measured while rows flow.
/// </summary>
[Collection(HeapMeasurementCollection.Name)]
public class OversizedSessionDeletionTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string SessionId = "22222222-2222-2222-2222-222222222222";
    private const string OtherTenantId = "33333333-3333-3333-3333-333333333333";
    private const string OtherSessionId = "44444444-4444-4444-4444-444444444444";

    private const long MiB = 1024 * 1024;

    /// <summary>What a run may hold on top of what the process held before it.</summary>
    private const long AllowedBytes = 16 * MiB;

    // Two text columns of nearly the largest size Table Storage takes, so a row is about 60 KB of
    // JSON and a table 70 MiB, more than four times the allowance.
    private const int RowsPerTable = 1200;
    private const int CharsPerColumn = 30_000;

    private readonly ITestOutputHelper _output;

    public OversizedSessionDeletionTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Snapshot_and_worker_delete_the_session_within_fixed_memory()
    {
        var heap = new HeapProbe();
        var session = new GeneratedSession(TenantId, SessionId, RowsPerTable, CharsPerColumn, heap.Sample);
        var flow = new SessionDeletionFlow(session.Storage(), session, new InMemoryManifestBlobService());

        var result = await flow.RequestDeletionAsync(TenantId, SessionId);
        var snapshotPeak = heap.Peak;
        await flow.Handler.HandleAsync(Assert.Single(flow.Queued));

        Report(("snapshot", snapshotPeak), ("snapshot and worker", heap.Peak));
        Assert.Equal(SessionDeletionEnqueueOutcome.Enqueued, result.Outcome);
        Assert.Equal(3 * RowsPerTable, session.RowsDeleted);
        Assert.Null(session.SessionRow);
        AssertBounded(heap);
    }

    [Fact]
    public async Task A_worker_that_died_in_the_middle_of_a_table_resumes_and_finishes()
    {
        var heap = new HeapProbe();
        var session = new GeneratedSession(TenantId, SessionId, RowsPerTable, CharsPerColumn, heap.Sample)
        {
            // The first batch of Signals goes through, the second fails.
            FailDeletionAfterRows = RowsPerTable + BlobStorageService.DeletionManifestKeysPerBatch,
        };
        var flow = new SessionDeletionFlow(session.Storage(), session, new InMemoryManifestBlobService());
        await flow.RequestDeletionAsync(TenantId, SessionId);
        var message = Assert.Single(flow.Queued);

        await Assert.ThrowsAsync<IOException>(() => flow.Handler.HandleAsync(message));
        Assert.Equal(RowsPerTable + BlobStorageService.DeletionManifestKeysPerBatch, session.RowsDeleted);
        session.FailDeletionAfterRows = null;
        await flow.Handler.HandleAsync(message);

        Assert.Equal(3 * RowsPerTable, session.RowsDeleted);
        Assert.Null(session.SessionRow);
        AssertBounded(heap);
    }

    [Fact]
    public async Task Retention_queues_the_oversized_session_and_the_next_tenant_within_fixed_memory()
    {
        var heap = new HeapProbe();
        var session = new GeneratedSession(TenantId, SessionId, RowsPerTable, CharsPerColumn, heap.Sample);
        var flow = new SessionDeletionFlow(session.Storage(), session, new InMemoryManifestBlobService());
        flow.AddTenant(TenantId);
        flow.AddTenant(OtherTenantId);
        flow.Maintenance.Setup(m => m.GetSessionsOlderThanAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((string tenantId, DateTime _, int _, bool _) => new List<SessionSummary>
            {
                new() { TenantId = tenantId, SessionId = tenantId == TenantId ? SessionId : OtherSessionId },
            });

        var result = await flow.RunRetentionAsync();

        Assert.Equal((2, 0, 0), (result.SessionsEnqueued, result.SessionsFailed, result.TenantsFailed));
        Assert.Equal(new[] { SessionId, OtherSessionId }, flow.Queued.Select(q => q.SessionId));
        AssertBounded(heap);
    }

    [Theory]
    [InlineData("summary", HttpStatusCode.OK)]
    [InlineData("full", HttpStatusCode.RequestEntityTooLarge)]
    [InlineData("download", HttpStatusCode.RequestEntityTooLarge)]
    public async Task Preview_answers_or_refuses_within_fixed_memory(string mode, HttpStatusCode expected)
    {
        var heap = new HeapProbe();
        var session = new GeneratedSession(TenantId, SessionId, RowsPerTable, CharsPerColumn, heap.Sample);
        var audit = new Mock<IMaintenanceRepository>();
        audit.Setup(m => m.LogAuditEntryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
            .ReturnsAsync(true);
        var (req, _) = EndpointHarness.Request(TenantId, queryString: "?mode=" + mode);

        var response = await new GetSessionDeletePreviewFunction(
            NullLogger<GetSessionDeletePreviewFunction>.Instance, new SmallBudgetBuilder(session),
            new SessionDeletionGuard(session, NullLogger<SessionDeletionGuard>.Instance),
            Mock.Of<ISessionRepository>(), audit.Object).Run(req, SessionId);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.RequestEntityTooLarge)
        {
            Assert.Equal(Constants.ApiErrorCodes.PayloadTooLarge, EndpointHarness.ErrorCode(response));
            Assert.True(session.RowsRead < RowsPerTable, "the build must stop at the budget, not read on");
        }
        AssertBounded(heap);
    }

    /// <summary>
    /// The in-memory build estimates what its rows cost. Rows of many small columns are where the
    /// objects outweigh the JSON, so there the estimate has to hold.
    /// </summary>
    [Fact]
    public async Task The_in_memory_budget_covers_the_managed_cost_of_small_columns()
    {
        var heap = new HeapProbe();
        var session = new GeneratedSession(TenantId, SessionId, rowsPerTable: 20_000, charsPerColumn: 1, heap.Sample, columns: 20);

        await Assert.ThrowsAsync<DeletionManifestTooLargeException>(() => new SmallBudgetBuilder(session).BuildAsync(
            TenantId, SessionId, "test", new DeletionActor { Type = "admin", Actor = "admin@contoso.com" }, new DeletionRetentionContext()));

        Report(("in-memory build with a budget of " + SmallBudgetBuilder.Budget / MiB + " MiB", heap.Peak));
        Assert.True(heap.Peak <= SmallBudgetBuilder.Budget + 2 * MiB, $"{heap.Peak / MiB} MiB held");
        // A row like this costs about 5 KiB, so 1,600 would fit. An estimate more than three times too
        // high would refuse exports that are harmless.
        Assert.True(session.RowsRead > 500, $"stopped after {session.RowsRead} rows");
    }

    private void AssertBounded(HeapProbe heap)
    {
        Report(("peak", heap.Peak));
        Assert.True(heap.Samples > 0, "the heap was never measured");
        Assert.True(heap.Peak <= AllowedBytes, $"{heap.Peak / MiB} MiB held, {AllowedBytes / MiB} MiB allowed");
    }

    private void Report(params (string What, long Bytes)[] measured)
    {
        foreach (var (what, bytes) in measured) _output.WriteLine($"{what}: {bytes / (double)MiB:F1} MiB");
    }

    private sealed class SmallBudgetBuilder(ISessionDeletionInventoryReader reader) : DeletionManifestBuilder(reader)
    {
        public const long Budget = 8 * MiB;
        protected internal override long InMemoryBudgetBytes => Budget;
    }

    /// <summary>Live managed bytes on top of those at construction.</summary>
    private sealed class HeapProbe
    {
        private readonly long _baseline = SettledBytes();

        public long Peak { get; private set; }
        public int Samples { get; private set; }

        public void Sample()
        {
            Samples++;
            Peak = Math.Max(Peak, LiveBytes() - _baseline);
        }

        // What the tests before this one left behind goes away over several collections. Memory that
        // is freed during the measurement would hide as much growth.
        private static long SettledBytes()
        {
            var bytes = LiveBytes();
            for (var quiet = 0; quiet < 3;)
            {
                Thread.Sleep(50);
                GC.WaitForPendingFinalizers();
                var now = LiveBytes();
                quiet = bytes - now < MiB / 16 ? quiet + 1 : 0;
                bytes = now;
            }
            return bytes;
        }

        private static long LiveBytes()
        {
            GC.Collect();
            return GC.GetTotalMemory(forceFullCollection: false);
        }
    }

    /// <summary>
    /// A session whose device-fed rows exist only while they are read, with the state of its Sessions
    /// row. Deleted rows are gone for the next reader, so the verification of the worker is real.
    /// </summary>
    private sealed class GeneratedSession : ISessionDeletionInventoryReader
    {
        private const int RowsPerSample = 100;

        private readonly string _tenantId;
        private readonly string _sessionId;
        private readonly int _charsPerColumn;
        private readonly int _columns;
        private readonly Action _sample;
        private readonly Dictionary<string, BitArray> _stored;

        public GeneratedSession(string tenantId, string sessionId, int rowsPerTable, int charsPerColumn, Action sample, int columns = 2)
        {
            _tenantId = tenantId;
            _sessionId = sessionId;
            _charsPerColumn = charsPerColumn;
            _columns = columns;
            _sample = sample;
            _stored = new[] { Constants.TableNames.Events, Constants.TableNames.Signals, Constants.TableNames.DecisionTransitions }
                .ToDictionary(table => table, _ => new BitArray(rowsPerTable, true));
            SessionRow = new TableEntity(tenantId, sessionId) { ["DeletionState"] = SessionDeletionState.None };
        }

        public TableEntity? SessionRow { get; private set; }
        public int RowsRead { get; private set; }
        public int RowsDeleted { get; private set; }

        /// <summary>The deletion that would go beyond this many rows throws.</summary>
        public int? FailDeletionAfterRows { get; set; }

        public async IAsyncEnumerable<TableEntity> QueryAsync(
            string tableName, string filter, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            var partition = $"{_tenantId}_{_sessionId}";
            if (!_stored.TryGetValue(tableName, out var stored) || filter != $"PartitionKey eq '{partition}'") yield break;
            for (var i = 0; i < stored.Length; i++)
            {
                if (!stored[i]) continue;
                if (RowsRead++ % RowsPerSample == 0) _sample();
                var row = new TableEntity(partition, i.ToString("D8"));
                for (var column = 0; column < _columns; column++)
                    row[$"Column{column}"] = $"{tableName} {i} ".PadRight(_charsPerColumn, 'x');
                yield return row;
            }
            _sample();
        }

        public Task<TableEntity?> GetSessionRowAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(sessionId == _sessionId ? SessionRow : new TableEntity(tenantId, sessionId));

        public Task<TableEntity?> GetSessionRowAsync(string tenantId, string sessionId, IEnumerable<string> select, CancellationToken cancellationToken = default)
            => GetSessionRowAsync(tenantId, sessionId, cancellationToken);

        public Task<TableEntity?> GetSessionsIndexRowAsync(string tenantId, string indexRowKey, CancellationToken cancellationToken = default)
            => Task.FromResult<TableEntity?>(null);

        public Task<TableEntity?> GetEntityOrNullAsync(string tableName, string partitionKey, string rowKey, CancellationToken cancellationToken = default)
            => Task.FromResult<TableEntity?>(null);

        public Task<TableEntity?> GetActiveSessionTombstoneAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<TableEntity?>(null);

        /// <summary>The storage service of the producer and the worker over this session.</summary>
        public TableStorageService Storage()
        {
            var storage = new Mock<TableStorageService>(Mock.Of<TableServiceClient>(), NullLogger<TableStorageService>.Instance);
            storage.Setup(s => s.GetSessionRowAsync(_tenantId, _sessionId, It.IsAny<CancellationToken>())).ReturnsAsync(() => SessionRow);
            storage.Setup(s => s.GetSessionDeletionRetryAtAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SessionDeletionBackoff>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime?)null);
            storage.Setup(s => s.CasSetSessionDeletionStateAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string sessionId, string from, string to, string? manifestId, CancellationToken _) =>
                {
                    if (sessionId == _sessionId)
                    {
                        Assert.Equal(from, SessionRow!.GetString("DeletionState"));
                        SessionRow["DeletionState"] = to;
                        if (manifestId != null) SessionRow["PendingDeletionManifestId"] = manifestId;
                    }
                    return new TableStorageService.SessionDeletionStateCasResult
                    {
                        Outcome = TableStorageService.SessionDeletionStateCasOutcome.Updated,
                        CurrentState = to,
                    };
                });
            storage.Setup(s => s.DeleteByExactKeysInBatchesAsync(
                    It.IsAny<string>(), It.IsAny<IReadOnlyList<(string Pk, string Rk)>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string table, IReadOnlyList<(string Pk, string Rk)> keys, CancellationToken _) =>
                {
                    // The mock keeps the arguments of every call; the keys would count as memory of the worker.
                    storage.Invocations.Clear();
                    return Delete(table, keys);
                });
            return storage.Object;
        }

        private DeletionBatchResult Delete(string table, IReadOnlyList<(string Pk, string Rk)> keys)
        {
            _sample();
            if (table == Constants.TableNames.Sessions)
            {
                Assert.All(_stored.Values, rows => Assert.False(rows.HasAnySet(), "the Sessions row goes last"));
                SessionRow = null;
                return new DeletionBatchResult(1, 1, 0);
            }
            if (RowsDeleted + keys.Count > FailDeletionAfterRows) throw new IOException("the worker died");

            var deleted = 0;
            foreach (var (_, rk) in keys)
            {
                var i = int.Parse(rk);
                if (_stored[table][i]) deleted++;
                _stored[table][i] = false;
            }
            RowsDeleted += deleted;
            return new DeletionBatchResult(keys.Count, deleted, keys.Count - deleted);
        }
    }
}
