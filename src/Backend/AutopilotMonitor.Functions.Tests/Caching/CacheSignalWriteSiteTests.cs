using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// Every writer of a row that other processes keep cached tells them, and only after the storage
/// call has returned: the tenant configuration, the platform settings, the Pro index, and the runs
/// that write many rule rows at once. The rule write paths themselves are in
/// <see cref="RuleCatalogCacheTests"/>, the bootstrap revocation in
/// <see cref="BootstrapSessionServiceTests"/>.
/// </summary>
public class CacheSignalWriteSiteTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Home = "11111111-1111-1111-1111-111111111111";
    private const string CustomerA = "33333333-3333-3333-3333-333333333333";
    private const string CustomerB = "44444444-4444-4444-4444-444444444444";

    private static readonly CacheSignal ConfigChanged = new(CacheSignalArea.TenantConfiguration, TenantId);
    private static readonly CacheSignal SettingsChanged = new(CacheSignalArea.AdminConfiguration, CacheSignalScope.All);
    private static readonly CacheSignal IndexChanged = new(CacheSignalArea.ProIndex, CacheSignalScope.All);

    // ── tenant configuration ────────────────────────────────────────────────

    private sealed class ConfigRig
    {
        public Mock<IConfigRepository> Repo { get; } = new();
        public StoredTenantConfig Stored { get; }
        public RecordingCacheSignals Signals { get; } = new();
        public List<int> RowsStoredAtEachSignal { get; } = new();
        public TenantConfigurationService Service { get; }

        public ConfigRig(TenantConfiguration? row)
        {
            Stored = Repo.BackWithRow(row);
            Signals.OnRaise = _ => RowsStoredAtEachSignal.Add(Stored.Writes.Count);
            Service = new TenantConfigurationService(
                Repo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()))
            {
                Signals = Signals,
            };
        }

        public Task<TenantConfigUpdate> RenameAsync(bool create = false)
        {
            static bool Rename(TenantConfiguration row)
            {
                row.CompanyName = "Renamed";
                return true;
            }

            return create
                ? Service.CreateOrUpdateAsync(TenantId, Rename, "test", "why")
                : Service.UpdateAsync(TenantId, Rename, "test", "why");
        }
    }

    private static TenantConfiguration Row()
    {
        var row = TenantConfiguration.CreateDefault(TenantId);
        row.DomainName = "contoso.com";
        row.CompanyName = "Contoso";
        return row;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_tenant_row_is_signalled_once_it_is_stored(bool created)
    {
        var rig = new ConfigRig(created ? null : Row());

        var update = await rig.RenameAsync(create: created);

        Assert.Equal(TenantConfigUpdateStatus.Updated, update.Status);
        Assert.Equal(new[] { ConfigChanged }, rig.Signals.Raised);
        Assert.Equal(new[] { 1 }, rig.RowsStoredAtEachSignal);
    }

    [Fact]
    public async Task A_tenant_write_that_throws_is_signalled_all_the_same()
    {
        var rig = new ConfigRig(Row());
        rig.Stored.ThrowOnWrite = new RequestFailedException(500, "the write may have landed");

        await Assert.ThrowsAsync<RequestFailedException>(() => rig.RenameAsync());

        Assert.Equal(new[] { ConfigChanged }, rig.Signals.Raised);
    }

    [Fact]
    public async Task A_tenant_write_that_loses_its_race_is_signalled_at_every_attempt()
    {
        var rig = new ConfigRig(Row());
        rig.Stored.RejectWrites = true;

        var update = await rig.RenameAsync();

        Assert.Equal(TenantConfigUpdateStatus.Conflict, update.Status);
        Assert.True(rig.Signals.Raised.Count > 1);
        Assert.All(rig.Signals.Raised, signal => Assert.Equal(ConfigChanged, signal));
    }

    [Fact]
    public async Task A_mutation_that_declines_stores_nothing_and_signals_nothing()
    {
        var rig = new ConfigRig(Row());

        var update = await rig.Service.UpdateAsync(TenantId, _ => false, "test", "why");

        Assert.Equal(TenantConfigUpdateStatus.Declined, update.Status);
        Assert.Empty(rig.Signals.Raised);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_contact_address_is_signalled_when_the_seed_landed(bool seeded, int signals)
    {
        var rig = new ConfigRig(Row());
        var stored = false;
        rig.Repo.Setup(r => r.TrySeedTenantContactEmailAsync(TenantId, "it@contoso.com"))
            .Callback(() => stored = true)
            .ReturnsAsync(seeded);
        var storedAtTheSignal = false;
        rig.Signals.OnRaise = _ => storedAtTheSignal = stored;

        Assert.Equal(seeded, await rig.Service.TrySeedContactEmailAsync(TenantId, " it@contoso.com "));

        Assert.Equal(signals, rig.Signals.Raised.Count(signal => signal == ConfigChanged));
        Assert.Equal(seeded, storedAtTheSignal);
    }

    [Fact]
    public async Task Dropping_a_tenant_row_everywhere_drops_the_copy_of_this_process_and_signals()
    {
        var rig = new ConfigRig(Row());
        await rig.Service.GetConfigurationAsync(TenantId);
        await rig.Service.GetConfigurationAsync(TenantId);
        rig.Repo.Verify(r => r.GetTenantConfigurationAsync(TenantId), Times.Once);

        await rig.Service.InvalidateEverywhereAsync(TenantId);
        await rig.Service.GetConfigurationAsync(TenantId);

        rig.Repo.Verify(r => r.GetTenantConfigurationAsync(TenantId), Times.Exactly(2));
        Assert.Equal(new[] { ConfigChanged }, rig.Signals.Raised);
    }

    // ── platform settings ───────────────────────────────────────────────────

    private sealed class SettingsRig
    {
        public Mock<IConfigRepository> Repo { get; } = new();
        public RecordingCacheSignals Signals { get; } = new();
        public AdminConfigurationService Service { get; }
        public bool Stored { get; private set; }
        public bool StoredAtTheSignal { get; private set; }

        public SettingsRig(AdminConfigurationUpdateResult result)
        {
            Repo.Setup(r => r.GetAdminConfigurationAsync()).ReturnsAsync(AdminConfiguration.CreateDefault());
            Repo.Setup(r => r.UpdateAdminConfigurationAsync(It.IsAny<Func<AdminConfiguration, string?>>(), It.IsAny<string>(), It.IsAny<string?>()))
                .Callback(() => Stored = true)
                .ReturnsAsync(result);
            Signals.OnRaise = _ => StoredAtTheSignal = Stored;
            Service = new AdminConfigurationService(
                Repo.Object, NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()))
            {
                Signals = Signals,
            };
        }
    }

    [Fact]
    public async Task Changed_platform_settings_are_signalled_once_they_are_stored_and_reloaded_here()
    {
        var rig = new SettingsRig(new AdminConfigurationUpdateResult { ChangedColumns = new[] { "MaintenanceMode" } });
        await rig.Service.GetConfigurationAsync();

        await rig.Service.UpdateAsync(_ => null, "admin@contoso.com");
        await rig.Service.GetConfigurationAsync();

        Assert.Equal(new[] { SettingsChanged }, rig.Signals.Raised);
        Assert.True(rig.StoredAtTheSignal);
        rig.Repo.Verify(r => r.GetAdminConfigurationAsync(), Times.Exactly(2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("refused by the mutation")]
    public async Task Platform_settings_that_did_not_change_signal_nothing(string? error)
    {
        var rig = new SettingsRig(new AdminConfigurationUpdateResult { Error = error });
        await rig.Service.GetConfigurationAsync();

        await rig.Service.UpdateAsync(_ => error, "admin@contoso.com");
        await rig.Service.GetConfigurationAsync();

        Assert.Empty(rig.Signals.Raised);
        rig.Repo.Verify(r => r.GetAdminConfigurationAsync(), Times.Once);
    }

    // ── Pro index and delegation changes ────────────────────────────────────

    private sealed class DelegationRig
    {
        public InMemoryCacheSignalStore Store { get; } = new();
        public Mock<IAdminRepository> Admin { get; } = new();
        public ManagedTenantProIndex Index { get; }
        public ProConferralService Conferral { get; }

        public DelegationRig(params string[] members)
        {
            // One set of signals for the three classes, as in a process: a batch of the conferral
            // service has to collect what the index and the configuration service raise.
            var signals = new CacheSignals();
            signals.Connect(Store, BackendRole.All, NullLogger.Instance);

            var rows = new[] { Home, CustomerA, CustomerB }.ToDictionary(
                id => id,
                id => new TenantConfiguration { TenantId = id, DomainName = "tenant.example", PlanTier = "pro", DataRetentionDays = 365 },
                StringComparer.OrdinalIgnoreCase);
            var configRepo = new Mock<IConfigRepository>();
            configRepo.Setup(c => c.GetTenantConfigurationAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => rows.GetValueOrDefault(id));
            configRepo.Setup(c => c.GetTenantConfigurationWithEtagAsync(It.IsAny<string>()))
                .ReturnsAsync((string id) => rows.TryGetValue(id, out var row) ? (row, "etag") : null);
            configRepo.Setup(c => c.TryReplaceTenantConfigurationAsync(
                    It.IsAny<TenantConfiguration>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .ReturnsAsync(true);

            Admin.Setup(a => a.GetAllTenantGroupsAsync()).ReturnsAsync(new List<TenantGroup>());
            Admin.Setup(a => a.GetGroupTenantsAsync(Constants.TenantGroupIds.ForHomeTenant(Home))).ReturnsAsync(members.ToList());

            var cache = new MemoryCache(new MemoryCacheOptions());
            Index = new ManagedTenantProIndex(Admin.Object, configRepo.Object, cache, NullLogger<ManagedTenantProIndex>.Instance)
            {
                Signals = signals,
            };
            var configs = new TenantConfigurationService(configRepo.Object, NullLogger<TenantConfigurationService>.Instance, cache, Index)
            {
                Signals = signals,
            };
            Conferral = new ProConferralService(
                Admin.Object, configs, Index, NullLogger<ProConferralService>.Instance, new TestTimeProvider(new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc)))
            {
                Signals = signals,
            };
        }

        /// <summary>The signals of every storage call.</summary>
        public CacheSignal[][] Written
            => Store.Writes
                .Select(write => write.Select(row => row.Signal).OrderBy(s => s.Area + s.Scope, StringComparer.Ordinal).ToArray())
                .ToArray();
    }

    [Fact]
    public async Task A_changed_index_is_signalled_and_rebuilt_here()
    {
        var rig = new DelegationRig();
        await rig.Index.GetConferringOwnerAsync(CustomerA);

        await rig.Index.InvalidateEverywhereAsync();
        await rig.Index.GetConferringOwnerAsync(CustomerA);

        Assert.Equal(new[] { new[] { IndexChanged } }, rig.Written);
        rig.Admin.Verify(a => a.GetAllTenantGroupsAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task A_delegation_change_is_one_storage_call_for_the_index_and_the_tenant()
    {
        var rig = new DelegationRig();

        await rig.Conferral.NotifyDelegationChangedAsync(CustomerA.ToUpperInvariant());

        Assert.Equal(
            new[] { new[] { IndexChanged, new CacheSignal(CacheSignalArea.TenantConfiguration, CustomerA) } },
            rig.Written);
    }

    [Fact]
    public async Task The_loss_of_a_whole_group_is_one_storage_call_for_all_its_tenants()
    {
        var rig = new DelegationRig(Home, CustomerA, CustomerB);

        await rig.Conferral.RecordLossForOwnedGroupAsync(Home, "home-downgraded");

        Assert.Equal(
            new[]
            {
                new[]
                {
                    IndexChanged,
                    new CacheSignal(CacheSignalArea.TenantConfiguration, CustomerA),
                    new CacheSignal(CacheSignalArea.TenantConfiguration, CustomerB),
                },
            },
            rig.Written);
    }

    // ── runs that write many rule rows ──────────────────────────────────────

    public static TheoryData<string> CatalogueRuns => new()
    {
        "gather: first access", "gather: reseed", "analyze: first access", "analyze: reseed", "ime: first access", "ime: reseed",
    };

    [Theory]
    [MemberData(nameof(CatalogueRuns))]
    public async Task A_run_over_a_built_in_catalogue_announces_its_rows_as_one_batch(string run)
    {
        var signals = new RecordingCacheSignals();
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.GetGatherRulesAsync(It.IsAny<string>())).ReturnsAsync(new List<GatherRule>());
        repo.Setup(r => r.GetAnalyzeRulesAsync(It.IsAny<string>())).ReturnsAsync(new List<AnalyzeRule>());
        repo.Setup(r => r.GetImeLogPatternsAsync(It.IsAny<string>())).ReturnsAsync(new List<ImeLogPattern>());
        repo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
        repo.Setup(r => r.StoreGatherRuleAsync(It.IsAny<GatherRule>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.StoreAnalyzeRuleAsync(It.IsAny<AnalyzeRule>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.StoreImeLogPatternAsync(It.IsAny<ImeLogPattern>(), It.IsAny<string>())).ReturnsAsync(true);
        var gather = new GatherRuleService(repo.Object, NullLogger<GatherRuleService>.Instance) { Role = BackendRole.All, Signals = signals };
        var analyze = new AnalyzeRuleService(repo.Object, NullLogger<AnalyzeRuleService>.Instance) { Role = BackendRole.All, Signals = signals };
        var ime = new ImeLogPatternService(repo.Object, NullLogger<ImeLogPatternService>.Instance) { Role = BackendRole.All, Signals = signals };

        Func<Task> act = run switch
        {
            "gather: first access" => () => gather.GetAllRulesForTenantAsync(TenantId),
            "gather: reseed" => () => gather.ReseedBuiltInRulesAsync(),
            "analyze: first access" => () => analyze.GetAllRulesForTenantAsync(TenantId),
            "analyze: reseed" => () => analyze.ReseedBuiltInRulesAsync(),
            "ime: first access" => () => ime.GetGlobalCatalogAsync(),
            "ime: reseed" => () => ime.ReseedBuiltInPatternsAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(run), run, null),
        };
        await act();

        Assert.Equal(1, signals.BatchesOpened);
    }

    [Fact]
    public async Task A_reseed_of_a_catalogue_is_one_signal_row_however_many_rule_rows_it_writes()
    {
        var store = new InMemoryCacheSignalStore();
        var signals = new CacheSignals();
        signals.Connect(store, BackendRole.All, NullLogger.Instance);

        // One table double for every table the run touches: the patterns and the catalogue stamp.
        var tableWrites = 0;
        var table = RuleCatalogCacheTests.MockTableClientReturning(new[]
        {
            new TableEntity("global", "IME-OLD-1") { ["Pattern"] = "^x$", ["Action"] = "espPhaseDetected", ["Enabled"] = true, ["IsBuiltIn"] = true },
        });
        table.Setup(c => c.UpsertEntityAsync(It.IsAny<TableEntity>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
            .Callback(() => tableWrites++)
            .ReturnsAsync(Mock.Of<Response>());
        table.Setup(c => c.DeleteEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), It.IsAny<CancellationToken>()))
            .Callback(() => tableWrites++)
            .ReturnsAsync(Mock.Of<Response>());
        var tables = new Mock<TableServiceClient>();
        tables.Setup(s => s.GetTableClient(It.IsAny<string>())).Returns(table.Object);
        var storage = new TableStorageService(tables.Object, NullLogger<TableStorageService>.Instance) { Signals = signals };
        var service = new ImeLogPatternService(
            new TableRuleRepository(storage, Mock.Of<IDataEventPublisher>()), NullLogger<ImeLogPatternService>.Instance)
        {
            Role = BackendRole.All,
            Signals = signals,
        };

        var (deleted, written) = await service.ReseedBuiltInPatternsAsync();

        Assert.Equal(1, deleted);
        Assert.True(written > 1);
        Assert.True(tableWrites >= deleted + written);
        var row = Assert.Single(Assert.Single(store.Writes));
        Assert.Equal(new CacheSignal(CacheSignalArea.ImeLogPatterns, CacheSignalScope.Global), row.Signal);
    }

    // ── source guards ───────────────────────────────────────────────────────

    private static readonly string BackendRoot = Path.Combine(TestRepository.Root(), "src", "Backend", "AutopilotMonitor.Functions");

    /// <summary>
    /// The drops that reach only the process they run in. A writer that used one of them instead of
    /// the signalling method next to it would bring back the wait for the cache lifetime on every
    /// other process, and no behaviour test of that writer would notice.
    /// </summary>
    private static readonly string[] LocalDrops =
    {
        "DropCachedCopy", "DropCachedGatherRules", "DropCachedRuleStates", "DropCachedImeLogPatterns", "RevalidateRememberedTokens",
    };

    /// <summary>Who may use a local drop: the listener all of them, a class with a signalling method its own.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> AllowedUsers = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["Services/Caching/CacheSignalListener.cs"] = LocalDrops,
        ["Services/TenantConfigurationService.cs"] = new[] { "DropCachedCopy" },
        ["Services/AdminConfigurationService.cs"] = new[] { "DropCachedCopy" },
        ["Services/ManagedTenantProIndex.cs"] = new[] { "DropCachedCopy" },
        ["Services/BootstrapSessionService.cs"] = new[] { "RevalidateRememberedTokens" },
    };

    private static readonly string AnyLocalDrop = "(?<name>" + string.Join("|", LocalDrops) + ")";

    // A call or a method group; declarations and comments are taken out before it runs.
    private static readonly Regex LocalDropUse = new(@"\b" + AnyLocalDrop + @"\b", RegexOptions.Compiled);
    private static readonly Regex LocalDropDeclaration = new(@"\bbool\s+" + AnyLocalDrop + @"\s*\(", RegexOptions.Compiled);
    private static readonly Regex Comment = new(@"//.*$", RegexOptions.Compiled | RegexOptions.Multiline);

    [Fact]
    public void Only_the_listener_and_the_owning_class_drop_a_copy_without_signalling()
    {
        var offenders = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in Directory.EnumerateFiles(BackendRoot, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(BackendRoot, path).Replace('\\', '/');
            if (rel.StartsWith("bin/", StringComparison.Ordinal) || rel.StartsWith("obj/", StringComparison.Ordinal))
                continue;

            var source = LocalDropDeclaration.Replace(Comment.Replace(File.ReadAllText(path), string.Empty), string.Empty);
            foreach (var use in LocalDropUse.Matches(source).Cast<System.Text.RegularExpressions.Match>())
            {
                var name = use.Groups["name"].Value;
                if (AllowedUsers.TryGetValue(rel, out var allowed) && allowed.Contains(name))
                    seen.Add($"{rel}:{name}");
                else
                    offenders.Add($"{rel} uses {name}: call the signalling method next to it, or the other processes keep their copies");
            }
        }

        Assert.True(offenders.Count == 0, string.Join("\n", offenders));

        // The other direction: an entry nobody uses any more would hide the next offender in that file.
        var stale = AllowedUsers
            .SelectMany(entry => entry.Value.Select(name => $"{entry.Key}:{name}"))
            .Where(entry => !seen.Contains(entry))
            .ToList();
        Assert.True(stale.Count == 0, "Allowed but not used any more: " + string.Join(", ", stale));
    }

    [Fact]
    public void The_reseed_from_github_announces_each_catalogue_as_one_batch()
    {
        var source = File.ReadAllText(Path.Combine(BackendRoot, "Functions", "Admin", "ReseedFromGitHubFunction.cs"));

        foreach (var method in new[] { "ReseedGatherAsync", "ReseedAnalyzeAsync", "ReseedImeAsync" })
        {
            var declared = Regex.Match(source, @"private async Task<[^>]+> " + method + @"\([^)]*\)\s*\{\s*(?<first>[^\n]+)");
            Assert.True(declared.Success, $"{method} not found");
            Assert.Equal("await using var signalBatch = Signals.BeginBatch();", declared.Groups["first"].Value.Trim());
        }
    }
}
