using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The reads and writes of <see cref="TablePeerBenchmarkRepository"/> against real Table Storage semantics: the
/// select lists and window filters of its three reads, the exclusion query, the partition replace of both
/// tables, and the finished months with their row-key ranges. The rows come from the production writers; a table
/// double would accept any select list or filter.
/// </summary>
[Trait("Category", Azurite.Category)]
public class PeerBenchmarkStorageTests
{
    private const string Tenant = "7b7b35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "8c8c35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string HybridLaptop = "11111111-1111-4111-8111-111111111111";
    private const string CloudPc = "22222222-2222-4222-8222-222222222222";
    private const string Kiosk = "33333333-3333-4333-8333-333333333333";
    private const string OldSession = "44444444-4444-4444-8444-444444444444";

    private static readonly DateTime StartedAt = DateTime.UtcNow.Date.AddDays(-3).AddHours(8);

    private static readonly string[] Tables =
    {
        Constants.TableNames.SessionTenantLookup, Constants.TableNames.Sessions, Constants.TableNames.Events,
        Constants.TableNames.SessionsIndex, Constants.TableNames.DeviceSnapshot, Constants.TableNames.PlatformStats,
        Constants.TableNames.TenantConfiguration, Constants.TableNames.SessionTimeBreakdowns,
        Constants.TableNames.AppInstallSummaries, Constants.TableNames.PeerBenchmarkTenantStats,
        Constants.TableNames.PeerBenchmarkResults, Constants.TableNames.PeerBenchmarkHistory,
    };

    private static (TableStorageService Storage, TablePeerBenchmarkRepository Repo) Create(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        foreach (var table in Tables)
            service.Setup(s => s.GetTableClient(table)).Returns(tables[table]);
        var storage = new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
        return (storage, new TablePeerBenchmarkRepository(storage));
    }

    private static async Task ConfigureAsync(AzuriteTables tables, string tenantId, bool excluded = false, bool viewOnly = false)
    {
        var config = TenantConfiguration.CreateDefault(tenantId);
        config.PeerBenchmarkExcluded = excluded;
        config.PeerBenchmarkViewOnly = viewOnly;
        await tables[Constants.TableNames.TenantConfiguration].UpsertEntityAsync(TableConfigRepository.ConvertToTenantTableEntity(config));
    }

    private static async Task RegisterAsync(TableStorageService storage, SessionRegistration registration)
    {
        var facts = RegisterSessionFunction.BuildServerFacts(
            RegisterSessionServerFactsTests.Request(new Uri("https://devices.example.net/api/agent/register-session")),
            new SecurityValidationResult());
        Assert.True(await storage.StoreSessionAsync(registration, facts), $"session {registration.SessionId} was not stored");
        // The enrollment counter that puts the tenant into the cross-tenant reads (its own writer, like the ingest path).
        await storage.IncrementTenantStatAsync(registration.TenantId, nameof(TenantStats.TotalEnrollments));
    }

    [Theory, AzuriteStore]
    public async Task Sessions_come_from_the_index_with_every_column_the_groups_need(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (storage, repo) = Create(tables);
        await ConfigureAsync(tables, Tenant);
        await RegisterAsync(storage, new SessionRegistration
        {
            TenantId = Tenant, SessionId = HybridLaptop, SerialNumber = "SN-1", StartedAt = StartedAt,
            Manufacturer = "Dell Inc.", Model = "Latitude 7430", IsHybridJoin = true,
        });
        await RegisterAsync(storage, new SessionRegistration
        {
            TenantId = Tenant, SessionId = CloudPc, SerialNumber = "SN-2", StartedAt = StartedAt,
            Manufacturer = "Microsoft Corporation", Model = "Virtual Machine", IsCloudPc = true,
        });
        await RegisterAsync(storage, new SessionRegistration
        {
            TenantId = Tenant, SessionId = Kiosk, SerialNumber = "SN-3", StartedAt = StartedAt,
            Manufacturer = "HP", Model = "EliteBook 840 G9", IsSelfDeployingProfile = true, EnrollmentType = "v1",
        });
        await RegisterAsync(storage, new SessionRegistration
        {
            TenantId = Tenant, SessionId = OldSession, SerialNumber = "SN-4", StartedAt = StartedAt.AddDays(-70),
            Manufacturer = "HP", Model = "EliteBook 840 G9",
        });

        var sessions = await repo.GetSessionsSinceAsync(StartedAt.AddDays(-60), CancellationToken.None);

        Assert.Equal(new[] { HybridLaptop, CloudPc, Kiosk }, sessions.Select(s => s.SessionId).OrderBy(id => id, StringComparer.Ordinal));
        Assert.All(sessions, s => Assert.Equal(Tenant, s.TenantId));
        var hybrid = sessions.Single(s => s.SessionId == HybridLaptop);
        Assert.Equal("Dell Inc.", hybrid.Manufacturer);
        Assert.Equal("Latitude 7430", hybrid.Model);
        Assert.Equal(StartedAt, hybrid.StartedAt);
        Assert.Equal(PeerBenchmarkGroups.UserDrivenHybrid, PeerBenchmarkRules.GroupOf(hybrid));
        Assert.Equal(PeerBenchmarkGroups.CloudPc, PeerBenchmarkRules.GroupOf(sessions.Single(s => s.SessionId == CloudPc)));
        Assert.Equal(PeerBenchmarkGroups.SelfDeploying, PeerBenchmarkRules.GroupOf(sessions.Single(s => s.SessionId == Kiosk)));
    }

    [Theory, AzuriteStore]
    public async Task Breakdowns_and_app_installs_come_back_through_their_projection_and_window(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (storage, repo) = Create(tables);
        await tables[Constants.TableNames.SessionTimeBreakdowns].UpsertEntityAsync(TableStorageService.BuildSessionTimeBreakdownEntity(new SessionTimeBreakdown
        {
            TenantId = Tenant,
            SessionId = HybridLaptop,
            AttributionVersion = TimeAttributionCalculator.CurrentVersion,
            WallClockSeconds = 2400,
            UnattributedSeconds = 120,
            BlockingAppCount = 7,
            QualityFlags = TimeAttributionFlags.BlockingSetTruncated,
            Segments = { new TimeAttributionSpan { SegmentKey = TimeAttributionSegments.EspApps, Seconds = 1500 } },
            OsUpdates = { new OsUpdateSpan { Outcome = OsUpdateOutcomes.Installed, Seconds = 600 } },
            RealmJoin = new RealmJoinAttribution { Outcome = RealmJoinOutcomes.Completed, RunSeconds = 900 },
        }));
        Assert.True(await storage.StoreAppInstallSummaryAsync(new AppInstallSummary
        {
            TenantId = Tenant, SessionId = HybridLaptop, AppId = "app-1", AppName = "Company Portal", Source = "winget",
            Status = "Succeeded", TerminalState = "Installed", DurationSeconds = 95, StartedAt = StartedAt.AddMinutes(10),
        }));

        var breakdown = Assert.Single(await repo.GetTimeBreakdownsSinceAsync(Tenant, DateTime.UtcNow.AddDays(-1), CancellationToken.None));
        var app = Assert.Single(await repo.GetAppInstallsSinceAsync(Tenant, StartedAt, CancellationToken.None));

        Assert.Equal(HybridLaptop, breakdown.SessionId);
        Assert.Equal(TimeAttributionCalculator.CurrentVersion, breakdown.AttributionVersion);
        Assert.Equal(120, breakdown.UnattributedSeconds);
        Assert.Equal(7, breakdown.BlockingAppCount);
        Assert.Equal(TimeAttributionFlags.BlockingSetTruncated, breakdown.QualityFlags);
        Assert.Equal(1500, breakdown.GetSegmentTotals()[TimeAttributionSegments.EspApps]);
        Assert.Equal(OsUpdateOutcomes.Installed, Assert.Single(breakdown.OsUpdates).Outcome);
        Assert.Equal(RealmJoinOutcomes.Completed, breakdown.RealmJoin?.Outcome);
        Assert.Equal(900, breakdown.RealmJoin?.RunSeconds);

        Assert.Equal(HybridLaptop, app.SessionId);
        Assert.Equal("Company Portal", app.AppName);
        Assert.Equal("winget", app.Source);
        Assert.Equal(95, app.DurationSeconds);
        Assert.True(MetricsMath.IsInstalled(app));
        Assert.False(app.AppIdCollision);

        // The windows: nothing computed after tomorrow, nothing started after the app.
        Assert.Empty(await repo.GetTimeBreakdownsSinceAsync(Tenant, DateTime.UtcNow.AddDays(1), CancellationToken.None));
        Assert.Empty(await repo.GetAppInstallsSinceAsync(Tenant, StartedAt.AddMinutes(11), CancellationToken.None));
        Assert.Empty(await repo.GetAppInstallsSinceAsync(OtherTenant, StartedAt, CancellationToken.None));
    }

    [Theory, AzuriteStore]
    public async Task Excluded_tenants_come_from_their_configuration_flag(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        await ConfigureAsync(tables, Tenant);
        await ConfigureAsync(tables, OtherTenant, excluded: true);

        var excluded = await repo.GetExcludedTenantIdsAsync(CancellationToken.None);

        Assert.Equal(new[] { OtherTenant }, excluded);
        Assert.Contains(OtherTenant.ToUpperInvariant(), excluded);
        Assert.Empty(await repo.GetViewOnlyTenantIdsAsync(CancellationToken.None));
    }

    [Theory, AzuriteStore]
    public async Task View_only_tenants_come_from_their_configuration_flag(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        await ConfigureAsync(tables, Tenant, viewOnly: true);
        await ConfigureAsync(tables, OtherTenant, excluded: true);

        var viewOnly = await repo.GetViewOnlyTenantIdsAsync(CancellationToken.None);

        Assert.Equal(new[] { Tenant }, viewOnly);
        Assert.Contains(Tenant.ToUpperInvariant(), viewOnly);
        Assert.Equal(new[] { OtherTenant }, await repo.GetExcludedTenantIdsAsync(CancellationToken.None));
    }

    [Theory, AzuriteStore]
    public async Task The_view_only_marker_reads_back_with_the_stats_and_the_comparison(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        var computedAt = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc);

        await repo.SaveTenantStatsAsync(new PeerBenchmarkTenantStats { TenantId = Tenant, ComputedAtUtc = computedAt, ViewOnly = true }, CancellationToken.None);
        await repo.SaveTenantStatsAsync(new PeerBenchmarkTenantStats { TenantId = OtherTenant, ComputedAtUtc = computedAt }, CancellationToken.None);
        await repo.SaveResultAsync(new PeerBenchmarkTenantResult { TenantId = Tenant, ComputedAtUtc = computedAt, ViewOnly = true }, CancellationToken.None);
        await repo.SaveResultAsync(new PeerBenchmarkTenantResult { TenantId = OtherTenant, ComputedAtUtc = computedAt }, CancellationToken.None);

        var stats = (await repo.GetAllTenantStatsAsync(CancellationToken.None)).ToDictionary(s => s.TenantId);
        Assert.True(stats[Tenant].ViewOnly);
        Assert.False(stats[OtherTenant].ViewOnly);
        Assert.True((await repo.GetResultAsync(Tenant, CancellationToken.None))!.ViewOnly);
        Assert.False((await repo.GetResultAsync(OtherTenant, CancellationToken.None))!.ViewOnly);
    }

    [Theory, AzuriteStore]
    public async Task Each_save_replaces_the_partition_and_reads_back_whole(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        var computedAt = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc);
        PeerBenchmarkGroupStats GroupStats(string group) => new()
        {
            Group = group, Succeeded = 25, Failed = 2, MedianDurationSeconds = 1830.5, SuccessRatePct = 92.6,
            DurationPercentiles = Enumerable.Range(1, 19).Select(i => i * 100.0).ToList(),
            SegmentMedians = { [TimeAttributionSegments.EspApps] = 900 },
            Apps = { new PeerBenchmarkAppStats { Key = "ime|company portal", AppName = "Company Portal", Installs = 12, MedianSeconds = 80 } },
        };

        await repo.SaveTenantStatsAsync(new PeerBenchmarkTenantStats
        {
            TenantId = Tenant, ComputedAtUtc = computedAt.AddDays(-1), VirtualMachineEnrollments = 1,
            Groups = { GroupStats(PeerBenchmarkGroups.UserDriven), GroupStats(PeerBenchmarkGroups.UserDrivenHybrid) },
        }, CancellationToken.None);
        await repo.SaveTenantStatsAsync(new PeerBenchmarkTenantStats
        {
            TenantId = Tenant, ComputedAtUtc = computedAt, VirtualMachineEnrollments = 3,
            Groups = { GroupStats(PeerBenchmarkGroups.UserDriven) },
        }, CancellationToken.None);

        var stats = Assert.Single(await repo.GetAllTenantStatsAsync(CancellationToken.None));
        Assert.Equal(computedAt, stats.ComputedAtUtc);
        Assert.Equal(3, stats.VirtualMachineEnrollments);
        var group = Assert.Single(stats.Groups);
        Assert.Equal(PeerBenchmarkGroups.UserDriven, group.Group);
        Assert.Equal(1830.5, group.MedianDurationSeconds);
        Assert.Equal(900, group.SegmentMedians[TimeAttributionSegments.EspApps]);
        Assert.Equal("Company Portal", Assert.Single(group.Apps).AppName);

        var metric = new PeerBenchmarkMetric { Own = 1830.5, Typical = 1700, P25 = 1500, P75 = 2100, BetterThanPct = 41.7 };
        await repo.SaveResultAsync(new PeerBenchmarkTenantResult
        {
            TenantId = Tenant, ComputedAtUtc = computedAt, VirtualMachineEnrollments = 3,
            Groups =
            {
                new PeerBenchmarkGroupResult
                {
                    Group = PeerBenchmarkGroups.UserDriven, WindowDays = 30, MinEnrollments = 20, OwnSucceeded = 25, OwnFailed = 2,
                    SmallGroup = true, Duration = metric, SuccessRate = metric,
                    Details = new PeerBenchmarkDetails { Apps = { new PeerBenchmarkAppComparison { AppName = "Company Portal", InstallDuration = metric } } },
                },
            },
            NotCompared =
            {
                new PeerBenchmarkNotCompared
                {
                    Group = PeerBenchmarkGroups.CloudPc, Reason = PeerBenchmarkNotComparedReasons.TooFewOrganizations,
                    WindowDays = 60, MinEnrollments = 10, OwnSucceeded = 4,
                },
            },
            OtherOrganizations = { [PeerBenchmarkGroups.UserDriven] = 12, [PeerBenchmarkGroups.CloudPc] = 7 },
        }, CancellationToken.None);

        var result = await repo.GetResultAsync(Tenant, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(computedAt, result!.ComputedAtUtc);
        var compared = Assert.Single(result.Groups);
        Assert.Equal(41.7, compared.Duration.BetterThanPct);
        Assert.True(compared.SmallGroup);
        // The operator's count comes back from its own column, beside the JSON the response is built from.
        Assert.Equal(12, result.OtherOrganizations[PeerBenchmarkGroups.UserDriven]);
        Assert.Equal(7, result.OtherOrganizations[PeerBenchmarkGroups.CloudPc]);
        Assert.Equal("Company Portal", Assert.Single(compared.Details!.Apps).AppName);
        Assert.Equal(PeerBenchmarkNotComparedReasons.TooFewOrganizations, Assert.Single(result.NotCompared).Reason);
        Assert.Null(await repo.GetResultAsync(OtherTenant, CancellationToken.None));
        Assert.Equal(new[] { Tenant }, await repo.GetStoredTenantIdsAsync(CancellationToken.None));

        await repo.DeleteTenantAsync(Tenant, CancellationToken.None);

        Assert.Empty(await repo.GetAllTenantStatsAsync(CancellationToken.None));
        Assert.Null(await repo.GetResultAsync(Tenant, CancellationToken.None));
        Assert.Empty(await repo.GetStoredTenantIdsAsync(CancellationToken.None));
    }

    // ── Finished months ──

    private static readonly DateTime OctoberEnd = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NovemberEnd = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static PeerBenchmarkMonthPoint Point(string tenantId, string group, DateTime monthEnd, bool own = true, bool firstTimeRight = true) => new()
    {
        TenantId = tenantId, Group = group, MonthEndUtc = monthEnd, ComputedAtUtc = new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc),
        OtherOrganizations = 14, ViewOnly = false, OwnSucceeded = own ? 38 : null, OwnFailed = own ? 2 : null,
        Duration = new PeerBenchmarkTrendMetric { Own = own ? 1830.5 : null, Typical = 1990, P25 = 1500.5, P75 = 2400, BetterThanPct = own ? 60 : null },
        SuccessRate = new PeerBenchmarkTrendMetric { Own = own ? 95 : null, Typical = 96.5, P25 = 92, P75 = 98.7, BetterThanPct = own ? 35 : null },
        FirstTimeRight = firstTimeRight
            ? new PeerBenchmarkTrendMetric { Own = own ? 90 : null, Typical = 88, P25 = 81.5, P75 = 94, BetterThanPct = own ? 65 : null }
            : null,
    };

    private static async Task<List<string>> RowKeysAsync(AzuriteTables tables, string partition)
    {
        var keys = new List<string>();
        await foreach (var row in tables[Constants.TableNames.PeerBenchmarkHistory].QueryAsync<TableEntity>(
            filter: TableClient.CreateQueryFilter($"PartitionKey eq {partition}")))
        {
            keys.Add(row.RowKey);
        }
        return keys;
    }

    [Theory, AzuriteStore]
    public async Task A_month_replaces_its_rows_and_reads_back_with_the_own_side_joined(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);

        await repo.SaveMonthAsync(Tenant, OctoberEnd, new[]
        {
            Point(Tenant, PeerBenchmarkGroups.UserDriven, OctoberEnd),
            Point(Tenant, PeerBenchmarkGroups.PreProvisioning, OctoberEnd, own: false, firstTimeRight: false),
        }, CancellationToken.None);
        await repo.SaveMonthAsync(Tenant, NovemberEnd, new[] { Point(Tenant, PeerBenchmarkGroups.UserDriven, NovemberEnd) }, CancellationToken.None);
        await repo.SaveMonthAsync(OtherTenant, OctoberEnd, new[] { Point(OtherTenant, PeerBenchmarkGroups.UserDriven, OctoberEnd) }, CancellationToken.None);

        Assert.Equal(new[]
        {
            "2026-10|others|user_driven", "2026-10|others|whiteglove", "2026-10|own|user_driven",
            "2026-11|others|user_driven", "2026-11|own|user_driven",
        }, await RowKeysAsync(tables, Tenant));
        var months = await repo.GetMonthsAsync(Tenant, CancellationToken.None);
        Assert.Equal(new[] { (OctoberEnd, "user_driven"), (OctoberEnd, "whiteglove"), (NovemberEnd, "user_driven") },
            months.Select(m => (m.MonthEndUtc, m.Group)));
        var october = months[0];
        Assert.Equal(38, october.OwnSucceeded);
        Assert.Equal(2, october.OwnFailed);
        Assert.Equal(14, october.OtherOrganizations);
        Assert.Equal(1830.5, october.Duration.Own);
        Assert.Equal(1990, october.Duration.Typical);
        Assert.Equal(1500.5, october.Duration.P25);
        Assert.Equal(2400, october.Duration.P75);
        Assert.Equal(60, october.Duration.BetterThanPct);
        Assert.Equal(35, october.SuccessRate.BetterThanPct);
        Assert.Equal(90, october.FirstTimeRight!.Own);
        Assert.Equal(81.5, october.FirstTimeRight.P25);
        var othersOnly = months[1];
        Assert.Null(othersOnly.OwnSucceeded);
        Assert.Null(othersOnly.Duration.Own);
        Assert.Null(othersOnly.Duration.BetterThanPct);
        Assert.Equal(96.5, othersOnly.SuccessRate.Typical);
        Assert.Null(othersOnly.FirstTimeRight);

        // A retried month replaces its rows; the other month and the other tenant stay as they are.
        await repo.SaveMonthAsync(Tenant, OctoberEnd, new[] { Point(Tenant, PeerBenchmarkGroups.UserDriven, OctoberEnd, own: false) }, CancellationToken.None);
        Assert.Equal(new[] { "2026-10|others|user_driven", "2026-11|others|user_driven", "2026-11|own|user_driven" }, await RowKeysAsync(tables, Tenant));
        await repo.SaveMonthAsync(Tenant, OctoberEnd, Array.Empty<PeerBenchmarkMonthPoint>(), CancellationToken.None);
        Assert.Equal(new[] { "2026-11|others|user_driven", "2026-11|own|user_driven" }, await RowKeysAsync(tables, Tenant));
        Assert.Equal(2, (await RowKeysAsync(tables, OtherTenant)).Count);

        // A point of another organization never lands in this partition.
        await Assert.ThrowsAsync<ArgumentException>(() => repo.SaveMonthAsync(
            Tenant, OctoberEnd, new[] { Point(OtherTenant, PeerBenchmarkGroups.UserDriven, OctoberEnd) }, CancellationToken.None));
    }

    [Theory, AzuriteStore]
    public async Task Markers_name_the_finished_months_and_tenant_rows_never_count_as_one(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        await repo.SaveMonthAsync(Tenant, OctoberEnd, new[] { Point(Tenant, PeerBenchmarkGroups.UserDriven, OctoberEnd) }, CancellationToken.None);

        Assert.Empty(await repo.GetFinishedMonthsAsync(CancellationToken.None));

        await repo.SaveMonthMarkerAsync(new PeerBenchmarkMonthMarker
        {
            MonthEndUtc = OctoberEnd, ComputedAtUtc = DateTime.UtcNow, Organizations = 40,
            Groups = { PeerBenchmarkGroups.UserDriven, PeerBenchmarkGroups.PreProvisioning }, OthersRows = 39, OwnRows = 31,
        }, CancellationToken.None);
        await repo.SaveMonthMarkerAsync(new PeerBenchmarkMonthMarker { MonthEndUtc = NovemberEnd, ComputedAtUtc = DateTime.UtcNow }, CancellationToken.None);

        Assert.Equal(new[] { "2026-10", "2026-11" }, (await repo.GetFinishedMonthsAsync(CancellationToken.None)).Order());
        var marker = await tables[Constants.TableNames.PeerBenchmarkHistory].GetEntityAsync<TableEntity>("global", "2026-10");
        Assert.Equal("user_driven,whiteglove", marker.Value.GetString("Groups"));
        Assert.Equal(40, marker.Value.GetInt32("Organizations"));
        Assert.Equal(OctoberEnd, marker.Value.GetDateTimeOffset("MonthEnd")?.UtcDateTime);
    }

    [Theory, AzuriteStore]
    public async Task The_retention_prune_takes_the_own_rows_of_months_that_ended_before_the_cutoff(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        await repo.SaveMonthAsync(Tenant, OctoberEnd, new[] { Point(Tenant, PeerBenchmarkGroups.UserDriven, OctoberEnd) }, CancellationToken.None);
        await repo.SaveMonthAsync(Tenant, NovemberEnd, new[] { Point(Tenant, PeerBenchmarkGroups.UserDriven, NovemberEnd) }, CancellationToken.None);
        await repo.SaveMonthAsync(OtherTenant, OctoberEnd, new[] { Point(OtherTenant, PeerBenchmarkGroups.UserDriven, OctoberEnd) }, CancellationToken.None);

        // A month that ends exactly at the cutoff stays.
        Assert.Equal(0, await repo.DeleteOwnMonthsEndedBeforeAsync(Tenant, OctoberEnd, CancellationToken.None));
        Assert.Equal(1, await repo.DeleteOwnMonthsEndedBeforeAsync(Tenant, NovemberEnd, CancellationToken.None));

        Assert.Equal(new[] { "2026-10|others|user_driven", "2026-11|others|user_driven", "2026-11|own|user_driven" }, await RowKeysAsync(tables, Tenant));
        var october = (await repo.GetMonthsAsync(Tenant, CancellationToken.None))[0];
        Assert.Null(october.OwnSucceeded);
        Assert.Null(october.Duration.Own);
        Assert.Equal(1990, october.Duration.Typical);
        Assert.Equal(2, (await RowKeysAsync(tables, OtherTenant)).Count);
    }

    [Theory, AzuriteStore]
    public async Task The_outer_bound_takes_every_row_of_months_that_ended_before_it_and_the_exclusion_the_partition(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var (_, repo) = Create(tables);
        foreach (var tenantId in new[] { Tenant, OtherTenant })
        {
            await repo.SaveMonthAsync(tenantId, OctoberEnd, new[] { Point(tenantId, PeerBenchmarkGroups.UserDriven, OctoberEnd) }, CancellationToken.None);
            await repo.SaveMonthAsync(tenantId, NovemberEnd, new[] { Point(tenantId, PeerBenchmarkGroups.UserDriven, NovemberEnd) }, CancellationToken.None);
        }
        await repo.SaveMonthMarkerAsync(new PeerBenchmarkMonthMarker { MonthEndUtc = OctoberEnd, ComputedAtUtc = DateTime.UtcNow }, CancellationToken.None);
        await repo.SaveMonthMarkerAsync(new PeerBenchmarkMonthMarker { MonthEndUtc = NovemberEnd, ComputedAtUtc = DateTime.UtcNow }, CancellationToken.None);

        Assert.Equal(5, await repo.DeleteMonthsEndedBeforeAsync(OctoberEnd.AddDays(14), CancellationToken.None));

        Assert.Equal(new[] { "2026-11|others|user_driven", "2026-11|own|user_driven" }, await RowKeysAsync(tables, Tenant));
        Assert.Equal(new[] { "2026-11|others|user_driven", "2026-11|own|user_driven" }, await RowKeysAsync(tables, OtherTenant));
        Assert.Equal(new[] { "2026-11" }, await repo.GetFinishedMonthsAsync(CancellationToken.None));

        Assert.Equal(2, await repo.DeleteMonthsAsync(Tenant, CancellationToken.None));

        Assert.Empty(await RowKeysAsync(tables, Tenant));
        Assert.Equal(2, (await RowKeysAsync(tables, OtherTenant)).Count);
        Assert.Equal(new[] { "2026-11" }, await repo.GetFinishedMonthsAsync(CancellationToken.None));
    }
}
