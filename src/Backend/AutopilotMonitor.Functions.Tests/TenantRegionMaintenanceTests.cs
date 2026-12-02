using System.Collections.Concurrent;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The maintenance run fills the Entra region of every tenant row without one: the backfill of the tenants
/// that existed before, and a first login whose lookup did not answer. A tenant that fails only counts and is
/// reported; a failing scan throws. It writes through the one conditional write path and stops at its run budget. Entra's "tenant not found" becomes a mark on the
/// row; only a change of the mark is logged (D-453), and the Global Admin check asks about every tenant.
/// </summary>
public class TenantRegionMaintenanceTests
{
    private const string NewTenant = "11111111-1111-1111-1111-111111111111";
    private const string OldTenant = "22222222-2222-2222-2222-222222222222";
    private const string FilledTenant = "33333333-3333-3333-3333-333333333333";
    private const string Tombstone = "44444444-4444-4444-4444-444444444444";
    private const string ThirdTenant = "55555555-5555-5555-5555-555555555555";

    private readonly Mock<IConfigRepository> _repo = new();
    private readonly Mock<TenantConfigurationService> _configs;
    private readonly Mock<IEntraTenantRegionLookup> _lookup = new();
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime MarkedAt = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);
    private static readonly EntraTenantRegionLookupResult Unknown = EntraTenantRegionLookupResult.NotFound("HTTP 400 AADSTS90002");

    private const string Admin = "admin@contoso.example";

    private readonly Mock<ILogger<TenantRegionMaintenance>> _log = new();
    private readonly Mock<OpsEventService> _ops = new(null!, null!, null!) { CallBase = false };
    private readonly TestTimeProvider _time = new(Now);
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly TenantRegionMaintenance _sut;
    private readonly MaintenanceTaskReporter _report = new();

    public TenantRegionMaintenanceTests()
    {
        _configs = new Mock<TenantConfigurationService>(
            _repo.Object, Mock.Of<ILogger<TenantConfigurationService>>(), Mock.Of<IMemoryCache>())
        { CallBase = false };
        _lookup
            .Setup(x => x.LookupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((tenantId, _) => _asked.Enqueue(tenantId))
            .ReturnsAsync(EntraTenantRegionLookupResult.Found(new EntraTenantRegion("EU", null)));
        _sut = new TenantRegionMaintenance(_repo.Object, _configs.Object, _lookup.Object, _ops.Object, _log.Object, _time);
    }

    private static TenantConfiguration Row(string tenantId, int onboardedDaysAgo, string? region = null, DateTime? notFoundSince = null)
    {
        var row = TenantConfiguration.CreateDefault(tenantId);
        row.DomainName = $"t{tenantId[0]}.example.com";
        row.OnboardedAt = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc).AddDays(-onboardedDaysAgo);
        row.TenantRegionScope = region;
        row.EntraTenantNotFoundSince = notFoundSince;
        return row;
    }

    private void Answer(string tenantId, EntraTenantRegionLookupResult result) =>
        _lookup
            .Setup(x => x.LookupAsync(tenantId, It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((asked, _) => _asked.Enqueue(asked))
            .ReturnsAsync(result);

    /// <summary>How many warnings contain <paramref name="text"/>: worker logs reach App Insights only from Warning.</summary>
    private int Warnings(string text) => _log.Invocations.Count(i =>
        i.Method.Name == nameof(ILogger.Log)
        && i.Arguments[0] is LogLevel.Warning
        && i.Arguments[2]?.ToString()?.Contains(text, StringComparison.Ordinal) == true);

    /// <summary>The scan sees <paramref name="rows"/>; each row also backs the conditional write of its tenant.</summary>
    private Dictionary<string, StoredTenantConfig> Stored(params TenantConfiguration[] rows)
    {
        _repo.Setup(r => r.GetAllTenantConfigurationsAsync())
            .ReturnsAsync(() => rows.Select(ConfigRepoMockExtensions.Clone).ToList());
        return rows.ToDictionary(r => r.TenantId, r => _configs.StubWrites(r.TenantId, ConfigRepoMockExtensions.Clone(r)));
    }

    [Fact]
    public async Task Fills_only_rows_without_a_region_and_never_the_offboarding_tombstone()
    {
        var tombstone = Row(Tombstone, 1);
        tombstone.Disabled = true;
        tombstone.DisabledReason = TenantOffboardFunction.OffboardingDisabledReason;
        var stores = Stored(Row(NewTenant, 1), Row(FilledTenant, 2, region: "NA"), tombstone);

        var filled = await _sut.RunAsync(_report);

        Assert.Equal(1, filled);
        Assert.Equal(new[] { NewTenant }, _asked);
        var (written, source, reason) = Assert.Single(stores[NewTenant].Writes);
        Assert.Equal("EU", written.TenantRegionScope);
        Assert.Equal(("maintenance", "Entra tenant region"), (source, reason));
        Assert.Empty(stores[FilledTenant].Writes);
        Assert.Empty(stores[Tombstone].Writes);
    }

    [Fact]
    public async Task Never_writes_UpdatedBy()
    {
        // D-061: background jobs leave the last human writer in place.
        var row = Row(NewTenant, 1);
        row.UpdatedBy = "admin@contoso.com";
        var stores = Stored(row);

        await _sut.RunAsync(_report);

        Assert.Equal("admin@contoso.com", Assert.Single(stores[NewTenant].Writes).Row.UpdatedBy);
    }

    [Fact]
    public async Task Asks_for_the_newest_tenant_first()
    {
        Stored(Row(OldTenant, 300), Row(NewTenant, 1));

        await _sut.RunAsync(_report);

        Assert.Equal(new[] { NewTenant, OldTenant }, _asked);
    }

    [Fact]
    public async Task Declines_when_the_stored_row_got_its_region_since_the_scan()
    {
        // The scan saw no region, but a first login stored one meanwhile: the fresh row decides.
        var stores = Stored(Row(NewTenant, 1));
        stores[NewTenant].Row!.TenantRegionScope = "EU";

        var filled = await _sut.RunAsync(_report);

        Assert.Equal(0, filled);
        Assert.Empty(stores[NewTenant].Writes);
    }

    [Fact]
    public async Task A_lookup_without_answer_writes_nothing_and_the_run_goes_on()
    {
        var stores = Stored(Row(NewTenant, 1), Row(OldTenant, 300));
        Answer(NewTenant, EntraTenantRegionLookupResult.Failed("timed out"));

        var filled = await _sut.RunAsync(_report);

        Assert.Equal(1, filled);
        Assert.Empty(stores[NewTenant].Writes);
        Assert.Equal("EU", Assert.Single(stores[OldTenant].Writes).Row.TenantRegionScope);
        // The tenant without answer makes the fill partial: it stays due and the summary says which and why.
        Assert.Equal(1, _report.FailureCount);
        Assert.Contains($"tenant {NewTenant}: timed out", _report.Summary);
        Assert.Contains("regions written 1", _report.Summary);
    }

    [Fact]
    public async Task Lookups_without_answer_are_one_summary_line_per_run()
    {
        Stored(Row(NewTenant, 1), Row(OldTenant, 300));
        Answer(NewTenant, EntraTenantRegionLookupResult.Failed("timed out"));
        Answer(OldTenant, EntraTenantRegionLookupResult.Failed("HTTP 503"));

        await _sut.RunAsync(_report);

        Assert.Equal(1, Warnings("2 of 2 tenant(s) without answer"));
        Assert.Equal(1, _log.Invocations.Count(i => i.Method.Name == nameof(ILogger.Log)));
    }

    // ---- Entra's "tenant not found" (D-453) ---------------------------------------------------

    [Fact]
    public async Task A_tenant_Entra_does_not_know_is_marked_once_with_one_warning()
    {
        var stores = Stored(Row(NewTenant, 1));
        Answer(NewTenant, Unknown);

        var filled = await _sut.RunAsync(_report);

        Assert.Equal(0, filled);
        var (written, source, reason) = Assert.Single(stores[NewTenant].Writes);
        Assert.Equal(Now.UtcDateTime, written.EntraTenantNotFoundSince);
        Assert.Null(written.TenantRegionScope);
        Assert.Equal(("maintenance", "Entra tenant not found"), (source, reason));
        Assert.Equal(1, Warnings("marked not found"));
        Assert.Equal(0, Warnings("without answer"));
    }

    [Fact]
    public async Task The_timer_run_records_an_ops_event_only_when_it_changed_a_mark()
    {
        // Every 2 hours the fill mostly finds nothing to do; then the ops timeline stays quiet.
        var stores = Stored(Row(NewTenant, 1), Row(OldTenant, 300));
        await _sut.RunAsync(_report);
        _ops.Verify(o => o.RecordEntraTenantCheckCompletedAsync(
            It.IsAny<EntraTenantCheckResult>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        Stored(Row(ThirdTenant, 1));
        Answer(ThirdTenant, Unknown);
        await _sut.RunAsync(_report);

        _ops.Verify(o => o.RecordEntraTenantCheckCompletedAsync(
            It.Is<EntraTenantCheckResult>(r => r.NewlyNotFound == 1 && r.NewlyNotFoundTenants.Single().TenantId == ThirdTenant),
            "maintenance run", "System.Maintenance"), Times.Once);
    }

    [Fact]
    public async Task The_timer_run_never_asks_about_a_marked_tenant()
    {
        // Settled until it answers in a check or one of its users signs in: no lookup, no failed dependency, no log.
        var stores = Stored(Row(NewTenant, 1, notFoundSince: MarkedAt), Row(OldTenant, 300));

        await _sut.RunAsync(_report);

        Assert.Equal(new[] { OldTenant }, _asked);
        Assert.Empty(stores[NewTenant].Writes);
        Assert.Equal(0, Warnings("Entra"));
    }

    [Fact]
    public async Task A_mark_set_since_the_scan_is_kept_and_not_logged_again()
    {
        // The scan saw no mark, but a check marked the tenant meanwhile: the fresh row decides.
        var stores = Stored(Row(NewTenant, 1));
        stores[NewTenant].Row!.EntraTenantNotFoundSince = MarkedAt;
        Answer(NewTenant, Unknown);

        await _sut.RunAsync(_report);

        Assert.Empty(stores[NewTenant].Writes);
        Assert.Equal(MarkedAt, stores[NewTenant].Row!.EntraTenantNotFoundSince);
        Assert.Equal(0, Warnings("marked not found"));
    }

    [Fact]
    public async Task Check_asks_every_tenant_and_counts_what_Entra_answered()
    {
        var tombstone = Row(Tombstone, 1);
        tombstone.Disabled = true;
        tombstone.DisabledReason = TenantOffboardFunction.OffboardingDisabledReason;
        var stores = Stored(
            Row(NewTenant, 1),                                         // found, region filled
            Row(OldTenant, 300),                                        // newly unknown to Entra
            Row(FilledTenant, 2, region: "NA", notFoundSince: MarkedAt),  // still unknown: nothing new
            Row(ThirdTenant, 3),                                        // no answer
            tombstone);
        Answer(OldTenant, Unknown);
        Answer(FilledTenant, Unknown);
        Answer(ThirdTenant, EntraTenantRegionLookupResult.Failed("timed out"));

        var result = await _sut.CheckAllTenantsAsync(Admin);

        Assert.Equal((4, 1, 2, 1, 0, 1, 0), (result!.Checked, result.Found, result.NotFound, result.NewlyNotFound, result.FoundAgain, result.Failed, result.Unchecked));
        Assert.Equal(new[] { new EntraTenantRef(OldTenant, "t2.example.com") }, result.NewlyNotFoundTenants);
        Assert.Empty(result.FoundAgainTenants);
        // What the check did reaches the operator's ops timeline, under the caller's name.
        _ops.Verify(o => o.RecordEntraTenantCheckCompletedAsync(result, "Check Now", Admin), Times.Once);
        Assert.Equal(new[] { NewTenant, OldTenant, FilledTenant, ThirdTenant }, _asked.Order());
        Assert.Equal("EU", Assert.Single(stores[NewTenant].Writes).Row.TenantRegionScope);
        Assert.Equal(Now.UtcDateTime, Assert.Single(stores[OldTenant].Writes).Row.EntraTenantNotFoundSince);
        Assert.Empty(stores[FilledTenant].Writes);
        Assert.Empty(stores[ThirdTenant].Writes);
        Assert.Empty(stores[Tombstone].Writes);
        Assert.Equal(1, Warnings("marked not found"));
        Assert.Equal(1, Warnings("1 of 4 tenant(s) without answer"));
    }

    [Fact]
    public async Task Check_ends_the_episode_of_a_tenant_that_answers_again()
    {
        var stores = Stored(Row(FilledTenant, 2, region: "EU", notFoundSince: MarkedAt));

        var result = await _sut.CheckAllTenantsAsync(Admin);

        Assert.Equal(1, result!.FoundAgain);
        Assert.Equal(new[] { new EntraTenantRef(FilledTenant, "t3.example.com") }, result.FoundAgainTenants);
        var written = Assert.Single(stores[FilledTenant].Writes).Row;
        Assert.Null(written.EntraTenantNotFoundSince);
        Assert.Equal("EU", written.TenantRegionScope);
        Assert.Equal(1, Warnings("again"));
    }

    [Fact]
    public async Task Check_counts_the_rest_as_unchecked_once_its_budget_is_spent()
    {
        var rows = new[] { Row(NewTenant, 1), Row(OldTenant, 2), Row(ThirdTenant, 3) };
        Stored(rows);
        // The scan itself outlasts the budget: no tenant is asked, all three count as unchecked.
        _repo.Setup(r => r.GetAllTenantConfigurationsAsync())
            .Callback(() => _time.SetUtcNow(Now + TenantRegionMaintenance.CheckBudget))
            .ReturnsAsync(() => rows.Select(ConfigRepoMockExtensions.Clone).ToList());

        var result = await _sut.CheckAllTenantsAsync(Admin);

        Assert.Equal((0, 3), (result!.Checked, result.Unchecked));
        Assert.Empty(_asked);
        Assert.Equal(1, Warnings("3 tenant(s) left unchecked"));
    }

    [Fact]
    public async Task A_second_check_on_the_same_instance_is_refused_while_the_first_runs()
    {
        Stored(Row(NewTenant, 1));
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource<EntraTenantRegionLookupResult>();
        _lookup
            .Setup(x => x.LookupAsync(NewTenant, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                entered.TrySetResult();
                return release.Task;
            });

        var first = _sut.CheckAllTenantsAsync(Admin);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(await _sut.CheckAllTenantsAsync(Admin));

        release.SetResult(EntraTenantRegionLookupResult.Found(new EntraTenantRegion("EU", null)));
        Assert.Equal(1, (await first)!.Found);
        Assert.NotNull(await _sut.CheckAllTenantsAsync(Admin));
    }

    [Fact]
    public async Task A_failing_write_is_logged_and_the_run_goes_on()
    {
        var stores = Stored(Row(NewTenant, 1), Row(OldTenant, 300));
        stores[NewTenant].ThrowOnRead = new InvalidOperationException("storage outage");

        var filled = await _sut.RunAsync(_report);

        Assert.Equal(1, filled);
        Assert.Single(stores[OldTenant].Writes);
        Assert.Equal(1, _report.FailureCount);
        Assert.Contains("storage outage", _report.Summary);
    }

    [Fact]
    public async Task Each_lookup_runs_with_its_own_budget()
    {
        CancellationToken seen = default;
        Stored(Row(NewTenant, 1));
        _lookup
            .Setup(x => x.LookupAsync(NewTenant, It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((_, ct) => seen = ct)
            .ReturnsAsync(EntraTenantRegionLookupResult.Found(new EntraTenantRegion("EU", null)));

        await _sut.RunAsync(_report);

        Assert.True(seen.CanBeCanceled);
        Assert.Equal(TimeSpan.FromSeconds(3), TenantRegionMaintenance.AttemptBudget);
    }

    [Fact]
    public async Task Stops_at_the_run_budget_and_leaves_the_rest_for_the_next_run()
    {
        var stores = Stored(Row(NewTenant, 1), Row(OldTenant, 2), Row(ThirdTenant, 3));
        // Every lookup takes a minute: two fit into the two-minute budget, the third waits for the next run.
        _lookup
            .Setup(x => x.LookupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((tenantId, _) =>
            {
                _asked.Enqueue(tenantId);
                _time.SetUtcNow(_time.GetUtcNow().AddSeconds(61));
            })
            .ReturnsAsync(EntraTenantRegionLookupResult.Found(new EntraTenantRegion("EU", null)));

        var filled = await _sut.RunAsync(_report);

        Assert.Equal(2, filled);
        Assert.Equal(new[] { NewTenant, OldTenant }, _asked);
        Assert.Empty(stores[ThirdTenant].Writes);
        Assert.Equal(0, _report.FailureCount);
        Assert.Contains("left for the next run 1", _report.Summary);
    }

    [Fact]
    public async Task A_failing_scan_fails_the_run_instead_of_reporting_nothing_filled()
    {
        // "0 regions written" would read as a healthy run; the maintenance runner records the exception as a failed task.
        _repo.Setup(r => r.GetAllTenantConfigurationsAsync()).ThrowsAsync(new InvalidOperationException("storage outage"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.RunAsync(_report));

        Assert.Equal("storage outage", thrown.Message);
        Assert.Empty(_asked);
    }
}
