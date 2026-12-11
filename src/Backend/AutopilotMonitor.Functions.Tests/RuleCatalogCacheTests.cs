using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The rule catalog read caches in TableStorageService.Rules.cs: a partition is queried once per
/// TTL, every write path invalidates it and tells the other processes, a change signal of another
/// process drops the named partition, hand-outs are clones, and a storage failure is served as the
/// usual empty result but never cached.
/// </summary>
public class RuleCatalogCacheTests
{
    private const string Tenant = "44444444-4444-4444-4444-444444444444";

    [Fact]
    public async Task GatherRules_QueriedOncePerTtl_HandOutsAreClones()
    {
        var (storage, gather, _, _) = BuildStorage(gatherRows: new[] { GatherRow("global", "GATHER-001") });

        var first = await storage.GetGatherRulesAsync("global");
        var second = await storage.GetGatherRulesAsync("global");

        VerifyQueries(gather, Times.Once());
        Assert.Single(first);
        Assert.NotSame(first[0], second[0]);

        // Mutating a hand-out (what GatherRuleService does for per-tenant overrides) never
        // reaches the shared snapshot.
        first[0].Enabled = false;
        first[0].Parameters["x"] = "y";
        var third = await storage.GetGatherRulesAsync("global");
        Assert.True(third[0].Enabled);
        Assert.Empty(third[0].Parameters);
    }

    [Fact]
    public async Task GatherRules_StoreAndDelete_InvalidateThePartition()
    {
        var (storage, gather, _, _) = BuildStorage(gatherRows: new[] { GatherRow("global", "GATHER-001") });

        await storage.GetGatherRulesAsync("global");
        await storage.StoreGatherRuleAsync(new GatherRule { RuleId = "GATHER-002", Title = "t" }, "global");
        await storage.GetGatherRulesAsync("global");
        VerifyQueries(gather, Times.Exactly(2));

        await storage.DeleteGatherRuleAsync("global", "GATHER-002");
        await storage.GetGatherRulesAsync("global");
        VerifyQueries(gather, Times.Exactly(3));

        // A different partition is unaffected by the global writes.
        await storage.GetGatherRulesAsync(Tenant);
        await storage.GetGatherRulesAsync(Tenant);
        VerifyQueries(gather, Times.Exactly(4));
    }

    [Fact]
    public async Task RuleStates_CachedPerTenant_ValuesAreClones_WritesInvalidate()
    {
        var stateRow = new TableEntity(Tenant, "GATHER-001") { ["Enabled"] = false };
        var (storage, _, states, _) = BuildStorage(stateRows: new[] { stateRow });

        var first = await storage.GetRuleStatesAsync(Tenant);
        var second = await storage.GetRuleStatesAsync(Tenant);
        VerifyQueries(states, Times.Once());
        Assert.False(first["GATHER-001"].Enabled);
        Assert.NotSame(first["GATHER-001"], second["GATHER-001"]);

        await storage.StoreRuleStateAsync(Tenant, "GATHER-001", new RuleState { Enabled = true });
        await storage.GetRuleStatesAsync(Tenant);
        VerifyQueries(states, Times.Exactly(2));

        await storage.DeleteRuleStateAsync(Tenant, "GATHER-001");
        await storage.GetRuleStatesAsync(Tenant);
        VerifyQueries(states, Times.Exactly(3));
    }

    [Fact]
    public async Task ImePatterns_CachedPerPartition_DeleteInvalidates()
    {
        var patternRow = new TableEntity("global", "IME-ESP-PHASE") { ["Pattern"] = "^x$", ["Action"] = "espPhaseDetected", ["Enabled"] = true };
        var (storage, _, _, patterns) = BuildStorage(patternRows: new[] { patternRow });

        var first = await storage.GetImeLogPatternsAsync("global");
        var second = await storage.GetImeLogPatternsAsync("global");
        VerifyQueries(patterns, Times.Once());
        Assert.NotSame(first[0], second[0]);

        await storage.DeleteImeLogPatternAsync("global", "IME-ESP-PHASE");
        await storage.GetImeLogPatternsAsync("global");
        VerifyQueries(patterns, Times.Exactly(2));
    }

    [Fact]
    public async Task StorageFailure_YieldsEmpty_ButIsNeverCached()
    {
        var gather = new Mock<TableClient>();
        var calls = 0;
        gather.Setup(c => c.QueryAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++calls == 1
                ? throw new RequestFailedException(503, "throttled")
                : AsAsyncPageable(new[] { GatherRow("global", "GATHER-001") }));
        var storage = BuildStorageWith(gather, new Mock<TableClient>(), new Mock<TableClient>());

        Assert.Empty(await storage.GetGatherRulesAsync("global"));
        Assert.Single(await storage.GetGatherRulesAsync("global"));
        Assert.Equal(2, calls);
    }

    // ── change signals ───────────────────────────────────────────────────────

    public static TheoryData<string, string, string> RuleWrites => new()
    {
        { "StoreGatherRule", CacheSignalArea.GatherRules, Tenant },
        { "DeleteGatherRule", CacheSignalArea.GatherRules, Tenant },
        { "StoreRuleState", CacheSignalArea.RuleStates, Tenant },
        { "DeleteRuleState", CacheSignalArea.RuleStates, Tenant },
        { "DeleteRuleStatesAcrossTenants", CacheSignalArea.RuleStates, CacheSignalScope.All },
        { "StoreAnalyzeRule", CacheSignalArea.AnalyzeRules, Tenant },
        { "DeleteAnalyzeRule", CacheSignalArea.AnalyzeRules, Tenant },
        { "StoreImeLogPattern", CacheSignalArea.ImeLogPatterns, Tenant },
        { "DeleteImeLogPattern", CacheSignalArea.ImeLogPatterns, Tenant },
    };

    private static Task WriteAsync(TableStorageService storage, string write) => write switch
    {
        "StoreGatherRule" => storage.StoreGatherRuleAsync(new GatherRule { RuleId = "GATHER-CUSTOM-1", Title = "t" }, Tenant),
        "DeleteGatherRule" => storage.DeleteGatherRuleAsync(Tenant, "GATHER-CUSTOM-1"),
        "StoreRuleState" => storage.StoreRuleStateAsync(Tenant, "GATHER-DEVICE-001", new RuleState { Enabled = false }),
        "DeleteRuleState" => storage.DeleteRuleStateAsync(Tenant, "GATHER-DEVICE-001"),
        "DeleteRuleStatesAcrossTenants" => storage.DeleteRuleStatesForRuleIdAcrossTenantsAsync("GATHER-DEVICE-001"),
        "StoreAnalyzeRule" => storage.StoreAnalyzeRuleAsync(new AnalyzeRule { RuleId = "ANALYZE-CUSTOM-1", Title = "t" }, Tenant),
        "DeleteAnalyzeRule" => storage.DeleteAnalyzeRuleAsync(Tenant, "ANALYZE-CUSTOM-1"),
        "StoreImeLogPattern" => storage.StoreImeLogPatternAsync(new ImeLogPattern { PatternId = "IME-CUSTOM-1", Pattern = "^x$", Action = "espPhaseDetected" }, Tenant),
        "DeleteImeLogPattern" => storage.DeleteImeLogPatternAsync(Tenant, "IME-CUSTOM-1"),
        _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
    };

    [Theory]
    [MemberData(nameof(RuleWrites))]
    public async Task A_rule_write_tells_the_other_processes_once_the_table_has_answered(string write, string area, string scope)
    {
        var signals = new RecordingCacheSignals();
        var tables = new SignalledTables(signals, stateRows: new[] { new TableEntity(Tenant, "GATHER-DEVICE-001") { ["Enabled"] = false } });
        var tableCallsAtTheSignal = -1;
        signals.OnRaise = _ => tableCallsAtTheSignal = tables.Writes;

        await WriteAsync(tables.Storage, write);

        Assert.Equal(new[] { new CacheSignal(area, scope) }, signals.Raised);
        Assert.Equal(1, tables.Writes);
        Assert.Equal(1, tableCallsAtTheSignal);
    }

    [Theory]
    [MemberData(nameof(RuleWrites))]
    public async Task A_rule_write_that_the_table_refuses_still_tells_the_other_processes(string write, string area, string scope)
    {
        var signals = new RecordingCacheSignals();
        var tables = new SignalledTables(
            signals,
            stateRows: new[] { new TableEntity(Tenant, "GATHER-DEVICE-001") { ["Enabled"] = false } },
            writeFailure: new RequestFailedException(500, "the write may have landed"));

        await WriteAsync(tables.Storage, write);

        Assert.Equal(new[] { new CacheSignal(area, scope) }, signals.Raised);
    }

    [Fact]
    public async Task A_cross_tenant_delete_that_is_refused_before_it_reaches_the_table_tells_nobody()
    {
        var signals = new RecordingCacheSignals();
        var tables = new SignalledTables(signals);

        // Outside the reserved built-in namespace: refused, nothing is read or written.
        Assert.Equal((0, -1), await tables.Storage.DeleteRuleStatesForRuleIdAcrossTenantsAsync("GATHER-CUSTOM-1"));

        Assert.Empty(signals.Raised);
        Assert.Equal(0, tables.Writes);
    }

    [Fact]
    public async Task A_signal_drops_the_named_partition_only_and_the_next_read_asks_the_table()
    {
        var (storage, gather, states, patterns) = BuildStorage(
            gatherRows: new[] { GatherRow("global", "GATHER-DEVICE-001") },
            stateRows: new[] { new TableEntity(Tenant, "GATHER-DEVICE-001") { ["Enabled"] = false } },
            patternRows: new[] { new TableEntity("global", "IME-ESP-PHASE") { ["Pattern"] = "^x$", ["Action"] = "espPhaseDetected", ["Enabled"] = true } });
        await storage.GetGatherRulesAsync("global");
        await storage.GetGatherRulesAsync(Tenant);
        await storage.GetRuleStatesAsync(Tenant);
        await storage.GetImeLogPatternsAsync("global");

        Assert.True(storage.DropCachedGatherRules("global"));
        Assert.False(storage.DropCachedGatherRules("global"));
        Assert.True(storage.DropCachedRuleStates(Tenant));
        Assert.True(storage.DropCachedImeLogPatterns("global"));
        Assert.False(storage.DropCachedImeLogPatterns(Tenant));

        await storage.GetGatherRulesAsync("global");
        await storage.GetGatherRulesAsync(Tenant);
        await storage.GetRuleStatesAsync(Tenant);
        await storage.GetImeLogPatternsAsync("global");
        VerifyQueries(gather, Times.Exactly(3));
        VerifyQueries(states, Times.Exactly(2));
        VerifyQueries(patterns, Times.Exactly(2));
    }

    [Fact]
    public async Task A_signal_for_every_key_drops_every_partition_of_that_catalogue()
    {
        var (storage, gather, states, _) = BuildStorage(
            gatherRows: new[] { GatherRow("global", "GATHER-DEVICE-001") },
            stateRows: new[] { new TableEntity(Tenant, "GATHER-DEVICE-001") { ["Enabled"] = false } });
        const string otherTenant = "55555555-5555-5555-5555-555555555555";
        await storage.GetRuleStatesAsync(Tenant);
        await storage.GetRuleStatesAsync(otherTenant);
        await storage.GetGatherRulesAsync("global");

        Assert.True(storage.DropCachedRuleStates(CacheSignalScope.All));
        Assert.False(storage.DropCachedRuleStates(CacheSignalScope.All));

        await storage.GetRuleStatesAsync(Tenant);
        await storage.GetRuleStatesAsync(otherTenant);
        await storage.GetGatherRulesAsync("global");
        VerifyQueries(states, Times.Exactly(4));
        VerifyQueries(gather, Times.Once());
    }

    /// <summary>
    /// A storage whose rule writes are counted and, on request, refused, with the signals of the test.
    /// </summary>
    private sealed class SignalledTables
    {
        private int _writes;

        public SignalledTables(RecordingCacheSignals signals, TableEntity[]? stateRows = null, Exception? writeFailure = null)
        {
            var tables = new[]
            {
                MockTableClientReturning(Array.Empty<TableEntity>()),
                MockTableClientReturning(stateRows ?? Array.Empty<TableEntity>()),
                MockTableClientReturning(Array.Empty<TableEntity>()),
                MockTableClientReturning(Array.Empty<TableEntity>()),
            };
            Storage = BuildStorageWith(tables[0], tables[1], tables[2], signals, analyze: tables[3]);

            // After BuildStorageWith: these replace its plain write setups.
            Task<Response> Write()
            {
                Interlocked.Increment(ref _writes);
                return writeFailure == null ? Task.FromResult(Mock.Of<Response>()) : Task.FromException<Response>(writeFailure);
            }

            foreach (var table in tables)
            {
                table.Setup(c => c.UpsertEntityAsync(It.IsAny<TableEntity>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
                    .Returns(Write);
                table.Setup(c => c.DeleteEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), It.IsAny<CancellationToken>()))
                    .Returns(Write);
            }
        }

        public TableStorageService Storage { get; }

        /// <summary>How many rows the storage has asked a table to write or delete.</summary>
        public int Writes => Volatile.Read(ref _writes);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static TableEntity GatherRow(string partition, string ruleId)
        => new(partition, ruleId) { ["Title"] = "Collect something", ["Enabled"] = true, ["IsBuiltIn"] = true };

    internal static (TableStorageService storage, Mock<TableClient> gather, Mock<TableClient> states, Mock<TableClient> patterns) BuildStorage(
        TableEntity[]? gatherRows = null, TableEntity[]? stateRows = null, TableEntity[]? patternRows = null)
    {
        var gather = MockTableClientReturning(gatherRows ?? Array.Empty<TableEntity>());
        var states = MockTableClientReturning(stateRows ?? Array.Empty<TableEntity>());
        var patterns = MockTableClientReturning(patternRows ?? Array.Empty<TableEntity>());
        return (BuildStorageWith(gather, states, patterns), gather, states, patterns);
    }

    /// <summary>
    /// A storage over table doubles. <paramref name="signals"/> stands in for the signals of the
    /// process; without it the storage raises into the unconnected ones, which do nothing.
    /// </summary>
    internal static TableStorageService BuildStorageWith(
        Mock<TableClient> gather, Mock<TableClient> states, Mock<TableClient> patterns,
        ICacheSignals? signals = null, Mock<TableClient>? analyze = null)
    {
        analyze ??= MockTableClientReturning(Array.Empty<TableEntity>());
        foreach (var m in new[] { gather, states, patterns, analyze })
        {
            m.Setup(c => c.UpsertEntityAsync(It.IsAny<TableEntity>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Mock.Of<Response>());
            m.Setup(c => c.DeleteEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Mock.Of<Response>());
        }
        var serviceClient = new Mock<TableServiceClient>();
        serviceClient.Setup(s => s.GetTableClient(Constants.TableNames.GatherRules)).Returns(gather.Object);
        serviceClient.Setup(s => s.GetTableClient(Constants.TableNames.RuleStates)).Returns(states.Object);
        serviceClient.Setup(s => s.GetTableClient(Constants.TableNames.ImeLogPatterns)).Returns(patterns.Object);
        serviceClient.Setup(s => s.GetTableClient(Constants.TableNames.AnalyzeRules)).Returns(analyze.Object);
        return new TableStorageService(serviceClient.Object, NullLogger<TableStorageService>.Instance)
        {
            Signals = signals ?? CacheSignals.Process,
        };
    }

    internal static Mock<TableClient> MockTableClientReturning(TableEntity[] rows)
    {
        var m = new Mock<TableClient>();
        m.Setup(c => c.QueryAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => AsAsyncPageable(rows));
        m.Setup(c => c.QueryAsync<TableEntity>(
                It.IsAny<Expression<Func<TableEntity, bool>>>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => AsAsyncPageable(rows));
        return m;
    }

    private static void VerifyQueries(Mock<TableClient> client, Times times)
        => client.Verify(c => c.QueryAsync<TableEntity>(
            It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), times);

    private static AsyncPageable<TableEntity> AsAsyncPageable(TableEntity[] entities)
    {
        var page = Page<TableEntity>.FromValues(entities, continuationToken: null, new Mock<Response>().Object);
        return AsyncPageable<TableEntity>.FromPages(new[] { page });
    }
}
