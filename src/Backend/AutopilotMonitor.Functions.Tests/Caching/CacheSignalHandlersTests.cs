using System.Reflection;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Analyze;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// The table a process applies change signals with, over the real services: every area has an
/// entry, each entry makes the next read of its cache go to storage and answers whether a copy was
/// held, and none of them raises a signal of its own.
/// </summary>
public class CacheSignalHandlersTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string OtherTenantId = "bbbbbbbb-cccc-dddd-eeee-ffffffffffff";
    private const string Token = "11111111-2222-3333-4444-555555555555";

    private sealed class Rig
    {
        public RecordingCacheSignals Signals { get; } = new();
        public Mock<IConfigRepository> ConfigRepo { get; } = new();
        public Mock<IAdminRepository> AdminRepo { get; } = new();
        public Mock<IRuleRepository> RuleRepo { get; } = new();
        public Mock<IBootstrapRepository> BootstrapRepo { get; } = new();
        public Mock<TableClient> GatherTable { get; } = RuleCatalogCacheTests.MockTableClientReturning(Array.Empty<TableEntity>());
        public Mock<TableClient> StatesTable { get; } = RuleCatalogCacheTests.MockTableClientReturning(Array.Empty<TableEntity>());
        public Mock<TableClient> PatternsTable { get; } = RuleCatalogCacheTests.MockTableClientReturning(Array.Empty<TableEntity>());

        public TenantConfigurationService Configs { get; }
        public AdminConfigurationService Admin { get; }
        public ManagedTenantProIndex Index { get; }
        public TableStorageService Storage { get; }
        public InterimTriggerRegistry Triggers { get; }
        public BootstrapSessionService Bootstrap { get; }
        public CacheSignalHandlers Handlers { get; }

        public Rig()
        {
            var row = TenantConfiguration.CreateDefault(TenantId);
            row.DomainName = "contoso.com";
            ConfigRepo.BackWithRow(row);
            ConfigRepo.Setup(r => r.GetAdminConfigurationAsync()).ReturnsAsync(AdminConfiguration.CreateDefault());
            AdminRepo.Setup(a => a.GetAllTenantGroupsAsync()).ReturnsAsync(new List<TenantGroup>());
            RuleRepo.Setup(r => r.GetAnalyzeRulesAsync(It.IsAny<string>())).ReturnsAsync(new List<AnalyzeRule>());
            RuleRepo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
            BootstrapRepo.Setup(r => r.ValidateBootstrapTokenAsync(Token)).ReturnsAsync(() => new BootstrapSession
            {
                TenantId = TenantId, ShortCode = "abc234", Token = Token, ExpiresAt = DateTime.UtcNow.AddHours(1),
            });

            Configs = new TenantConfigurationService(
                ConfigRepo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()))
            {
                Signals = Signals,
            };
            Admin = new AdminConfigurationService(
                ConfigRepo.Object, NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()))
            {
                Signals = Signals,
            };
            Index = new ManagedTenantProIndex(
                AdminRepo.Object, ConfigRepo.Object, new MemoryCache(new MemoryCacheOptions()), NullLogger<ManagedTenantProIndex>.Instance)
            {
                Signals = Signals,
            };
            Storage = RuleCatalogCacheTests.BuildStorageWith(GatherTable, StatesTable, PatternsTable, Signals);
            // The portal role: the rule service reads the catalogue and never reconciles it.
            var analyzeRules = new AnalyzeRuleService(RuleRepo.Object, NullLogger<AnalyzeRuleService>.Instance)
            {
                Role = BackendRole.Portal,
                Signals = Signals,
            };
            Triggers = new InterimTriggerRegistry(analyzeRules, NullLogger<InterimTriggerRegistry>.Instance);
            Bootstrap = new BootstrapSessionService(
                BootstrapRepo.Object, NullLogger<BootstrapSessionService>.Instance, new MemoryCache(new MemoryCacheOptions()))
            {
                Signals = Signals,
            };

            Handlers = new CacheSignalHandlers(Configs, Admin, Index, Storage, Triggers, Bootstrap);
        }

        /// <summary>How often the interim triggers were derived, counted by their read of the shared catalogue.</summary>
        public int TriggerDerivations => RuleRepo.Invocations.Count(i =>
            i.Method.Name == nameof(IRuleRepository.GetAnalyzeRulesAsync) && Equals(i.Arguments[0], "global"));

        /// <summary>For one area: a read through its cache, how often that read has reached storage, and the scope of a signal for it.</summary>
        public (Func<Task> Read, Func<int> StorageReads, string Scope) Probe(string area) => area switch
        {
            CacheSignalArea.TenantConfiguration => (
                () => Configs.GetConfigurationAsync(TenantId),
                () => Calls(ConfigRepo, nameof(IConfigRepository.GetTenantConfigurationAsync)),
                TenantId),
            CacheSignalArea.AdminConfiguration => (
                () => Admin.GetConfigurationAsync(),
                () => Calls(ConfigRepo, nameof(IConfigRepository.GetAdminConfigurationAsync)),
                CacheSignalScope.All),
            CacheSignalArea.ProIndex => (
                () => Index.GetConferringOwnerAsync(TenantId),
                () => Calls(AdminRepo, nameof(IAdminRepository.GetAllTenantGroupsAsync)),
                CacheSignalScope.All),
            CacheSignalArea.GatherRules => (
                () => Storage.GetGatherRulesAsync(TenantId),
                () => Calls(GatherTable, nameof(TableClient.QueryAsync)),
                TenantId),
            CacheSignalArea.RuleStates => (
                () => Storage.GetRuleStatesAsync(TenantId),
                () => Calls(StatesTable, nameof(TableClient.QueryAsync)),
                TenantId),
            CacheSignalArea.ImeLogPatterns => (
                () => Storage.GetImeLogPatternsAsync(CacheSignalScope.Global),
                () => Calls(PatternsTable, nameof(TableClient.QueryAsync)),
                CacheSignalScope.Global),
            CacheSignalArea.AnalyzeRules => (
                () => Triggers.GetAsync(TenantId),
                () => TriggerDerivations,
                TenantId),
            CacheSignalArea.BootstrapTokens => (
                () => Bootstrap.ValidateTokenAsync(Token),
                () => Calls(BootstrapRepo, nameof(IBootstrapRepository.ValidateBootstrapTokenAsync)),
                TenantId),
            _ => throw new ArgumentOutOfRangeException(nameof(area), area, "no probe for this area: add one"),
        };

        private static int Calls<T>(Mock<T> mock, string method) where T : class
            => mock.Invocations.Count(i => i.Method.Name == method);
    }

    /// <summary>The areas the code declares, read from the constants and not from the table under test.</summary>
    private static string[] DeclaredAreas()
        => typeof(CacheSignalArea)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

    public static TheoryData<string> Areas()
    {
        var data = new TheoryData<string>();
        foreach (var area in DeclaredAreas())
            data.Add(area);
        return data;
    }

    [Fact]
    public void Every_declared_area_has_an_entry_and_the_table_has_no_other()
    {
        var declared = DeclaredAreas();

        // The reflection finds the constants: without this an empty list would equal an empty table.
        Assert.Contains("tenant-config", declared);
        Assert.Equal(declared.OrderBy(a => a, StringComparer.Ordinal), new Rig().Handlers.Areas.OrderBy(a => a, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Areas))]
    public async Task A_signal_makes_the_next_read_go_to_storage_and_answers_whether_a_copy_was_held(string area)
    {
        var rig = new Rig();
        var (read, storageReads, scope) = rig.Probe(area);
        var drop = rig.Handlers.For(area)!;

        // Nothing read yet: nothing held.
        Assert.False(drop(scope));

        await read();
        var loaded = storageReads();
        await read();
        Assert.Equal(loaded, storageReads());

        Assert.True(drop(scope));
        Assert.False(drop(scope));

        await read();
        var reloaded = storageReads();
        Assert.True(reloaded > loaded, $"after a signal for {area} the next read still answered from memory");
        await read();
        Assert.Equal(reloaded, storageReads());
    }

    [Theory]
    [MemberData(nameof(Areas))]
    public async Task Applying_a_signal_raises_none(string area)
    {
        var rig = new Rig();
        var (read, _, scope) = rig.Probe(area);
        await read();

        rig.Handlers.For(area)!(scope);
        rig.Handlers.For(area)!(CacheSignalScope.All);
        await read();

        Assert.Empty(rig.Signals.Raised);
        Assert.Equal(0, rig.Signals.BatchesOpened);
    }

    [Theory]
    [InlineData(CacheSignalArea.TenantConfiguration)]
    [InlineData(CacheSignalArea.GatherRules)]
    [InlineData(CacheSignalArea.RuleStates)]
    [InlineData(CacheSignalArea.AnalyzeRules)]
    public async Task A_signal_for_another_tenant_leaves_the_copy_alone(string area)
    {
        var rig = new Rig();
        var (read, storageReads, _) = rig.Probe(area);
        await read();
        var loaded = storageReads();

        Assert.False(rig.Handlers.For(area)!(OtherTenantId));

        await read();
        Assert.Equal(loaded, storageReads());
    }

    [Fact]
    public void An_area_this_build_does_not_know_has_no_entry()
    {
        Assert.Null(new Rig().Handlers.For("an-area-of-a-newer-build"));
    }

    // ── the interim triggers, derived from the analyze rules and the rule states ──

    [Fact]
    public async Task A_change_of_the_rule_states_drops_the_interim_triggers_too_also_when_the_states_were_held()
    {
        var rig = new Rig();
        await rig.Storage.GetRuleStatesAsync(TenantId);
        await rig.Triggers.GetAsync(TenantId);
        var derived = rig.TriggerDerivations;

        Assert.True(rig.Handlers.For(CacheSignalArea.RuleStates)!(TenantId));

        // Both drops ran: the states were held, and the triggers are derived again all the same.
        await rig.Triggers.GetAsync(TenantId);
        Assert.Equal(derived + 1, rig.TriggerDerivations);
    }

    [Fact]
    public async Task A_change_of_the_rule_states_is_held_when_only_the_interim_triggers_were()
    {
        var rig = new Rig();
        await rig.Triggers.GetAsync(TenantId);

        Assert.True(rig.Handlers.For(CacheSignalArea.RuleStates)!(TenantId));
    }

    [Theory]
    [InlineData(CacheSignalScope.Global)]
    [InlineData(CacheSignalScope.All)]
    public async Task A_change_of_the_shared_rules_drops_the_interim_triggers_of_every_tenant(string scope)
    {
        var rig = new Rig();
        await rig.Triggers.GetAsync(TenantId);
        await rig.Triggers.GetAsync(OtherTenantId);
        var derived = rig.TriggerDerivations;

        Assert.True(rig.Handlers.For(CacheSignalArea.AnalyzeRules)!(scope));
        Assert.False(rig.Handlers.For(CacheSignalArea.AnalyzeRules)!(scope));

        await rig.Triggers.GetAsync(TenantId);
        await rig.Triggers.GetAsync(OtherTenantId);
        Assert.Equal(derived + 2, rig.TriggerDerivations);
    }

    [Fact]
    public async Task A_change_of_one_tenants_rules_drops_only_that_tenants_interim_triggers()
    {
        var rig = new Rig();
        await rig.Triggers.GetAsync(TenantId);
        await rig.Triggers.GetAsync(OtherTenantId);
        var derived = rig.TriggerDerivations;

        Assert.True(rig.Handlers.For(CacheSignalArea.AnalyzeRules)!(TenantId));

        await rig.Triggers.GetAsync(TenantId);
        await rig.Triggers.GetAsync(OtherTenantId);
        Assert.Equal(derived + 1, rig.TriggerDerivations);
    }
}
