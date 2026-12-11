using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A process that starts on a catalogue an earlier process of the same build wrote writes nothing.
/// The rows pass through the real writer and the real mapper, because that is where the two sides
/// of the reconcile come apart: the table holds no null text, so a field a built-in definition
/// leaves out is stored as "" and read back as "". A comparison that takes that for a change
/// rewrites the rule in every new process, and each rewrite raises a change signal that makes every
/// other process drop its copy.
/// </summary>
public class BuiltInCatalogueReconcileTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    [Fact]
    public async Task A_second_process_rewrites_no_gather_rule()
    {
        var table = new StoredCatalogue();
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.StoreGatherRuleAsync(It.IsAny<GatherRule>(), It.IsAny<string>()))
            .Returns<GatherRule, string>((rule, partition) => table.Storage.StoreGatherRuleAsync(rule, partition));
        repo.Setup(r => r.GetGatherRulesAsync(It.IsAny<string>()))
            .ReturnsAsync((string partition) => table.Rows(partition).Select(table.Storage.MapToGatherRule).ToList());
        repo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
        GatherRuleService NewProcess() => new(repo.Object, NullLogger<GatherRuleService>.Instance) { Role = BackendRole.All };

        await NewProcess().GetAllRulesForTenantAsync(TenantId);
        Assert.Equal(BuiltInGatherRules.GetAll().Count, table.Rows("global").Count);
        // The case that used to differ: a rule without a trigger phase.
        Assert.Contains(BuiltInGatherRules.GetAll(), r => r.TriggerPhase == null);
        repo.Invocations.Clear();

        await NewProcess().GetAllRulesForTenantAsync(TenantId);

        AssertNothingWritten(repo);
    }

    [Fact]
    public async Task A_second_process_rewrites_no_analyze_rule()
    {
        var table = new StoredCatalogue();
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.StoreAnalyzeRuleAsync(It.IsAny<AnalyzeRule>(), It.IsAny<string>()))
            .Returns<AnalyzeRule, string>((rule, partition) => table.Storage.StoreAnalyzeRuleAsync(rule, partition));
        repo.Setup(r => r.GetAnalyzeRulesAsync(It.IsAny<string>()))
            .ReturnsAsync((string partition) => table.Rows(partition).Select(table.Storage.MapToAnalyzeRule).ToList());
        repo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
        AnalyzeRuleService NewProcess() => new(repo.Object, NullLogger<AnalyzeRuleService>.Instance) { Role = BackendRole.All };

        await NewProcess().GetAllRulesForTenantAsync(TenantId);
        Assert.Equal(BuiltInAnalyzeRules.GetAll().Count, table.Rows("global").Count);
        repo.Invocations.Clear();

        await NewProcess().GetAllRulesForTenantAsync(TenantId);

        AssertNothingWritten(repo);
    }

    [Fact]
    public async Task A_second_process_rewrites_no_ime_pattern()
    {
        var table = new StoredCatalogue();
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.StoreImeLogPatternAsync(It.IsAny<ImeLogPattern>(), It.IsAny<string>()))
            .Returns<ImeLogPattern, string>((pattern, partition) => table.Storage.StoreImeLogPatternAsync(pattern, partition));
        repo.Setup(r => r.GetImeLogPatternsAsync(It.IsAny<string>()))
            .ReturnsAsync((string partition) => table.Rows(partition).Select(table.Storage.MapToImeLogPattern).ToList());
        ImeLogPatternService NewProcess() => new(repo.Object, NullLogger<ImeLogPatternService>.Instance) { Role = BackendRole.All };

        await NewProcess().GetGlobalCatalogAsync();
        Assert.Equal(BuiltInImeLogPatterns.GetAll().Count, table.Rows("global").Count);
        repo.Invocations.Clear();

        await NewProcess().GetGlobalCatalogAsync();

        AssertNothingWritten(repo);
    }

    [Theory]
    [InlineData(null, "", true)]
    [InlineData("", null, true)]
    [InlineData(null, "AccountSetup", false)]
    [InlineData("AccountSetup", "FinalizingSetup", false)]
    public void A_text_that_is_not_set_equals_its_stored_form_and_nothing_else(string? builtIn, string? stored, bool same)
    {
        var a = BuiltInGatherRules.GetAll()[0];
        var b = BuiltInGatherRules.GetAll()[0];
        a.TriggerPhase = builtIn!;
        b.TriggerPhase = stored!;

        Assert.Equal(same, GatherRuleService.ContentEquivalent(a, b));
    }

    private static void AssertNothingWritten(Mock<IRuleRepository> repo)
    {
        var writes = repo.Invocations
            .Where(i => !i.Method.Name.StartsWith("Get", StringComparison.Ordinal))
            .Select(i => i.Method.Name + " " + (i.Arguments[0] switch
            {
                GatherRule g => g.RuleId,
                AnalyzeRule a => a.RuleId,
                ImeLogPattern p => p.PatternId,
                var other => other?.ToString(),
            }))
            .ToList();

        Assert.True(writes.Count == 0, "a process that found the catalogue of its own build wrote to it:\n  " + string.Join("\n  ", writes));
    }

    /// <summary>The rule tables as the real <see cref="TableStorageService"/> writes them, kept in memory.</summary>
    private sealed class StoredCatalogue
    {
        private readonly Dictionary<(string Partition, string Row), TableEntity> _rows = new();

        public StoredCatalogue()
        {
            var tableClient = new Mock<TableClient>();
            tableClient
                .Setup(c => c.UpsertEntityAsync(It.IsAny<TableEntity>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
                .Returns<TableEntity, TableUpdateMode, CancellationToken>((entity, _, _) =>
                {
                    _rows[(entity.PartitionKey, entity.RowKey)] = entity;
                    return Task.FromResult(new Mock<Response>().Object);
                });
            var serviceClient = new Mock<TableServiceClient>();
            serviceClient.Setup(c => c.GetTableClient(It.IsAny<string>())).Returns(tableClient.Object);
            Storage = new TableStorageService(serviceClient.Object, NullLogger<TableStorageService>.Instance);
        }

        public TableStorageService Storage { get; }

        public List<TableEntity> Rows(string partition) => _rows.Where(r => r.Key.Partition == partition).Select(r => r.Value).ToList();
    }
}
