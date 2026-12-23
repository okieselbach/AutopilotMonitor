using System;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Pins the two point-read semantics of <see cref="TenantConfigurationService"/>:
/// <see cref="TenantConfigurationService.GetConfigurationIfExistsAsync"/> PROPAGATES storage
/// failures (a caller like the delegated config/all subset must fail the request rather than
/// silently drop a tenant), while <see cref="TenantConfigurationService.TryGetConfigurationAsync"/>
/// maps them to exists=false (agent security gates fail closed). That no read creates a row is
/// pinned by <see cref="TenantConfigCreationGuardTests"/>.
/// </summary>
public sealed class TenantConfigurationServiceReadSemanticsTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";

    private static (TenantConfigurationService service, Mock<IConfigRepository> repo) Build()
    {
        var repo = new Mock<IConfigRepository>(MockBehavior.Strict);
        var service = new TenantConfigurationService(
            repo.Object,
            Mock.Of<ILogger<TenantConfigurationService>>(),
            new MemoryCache(new MemoryCacheOptions()));
        return (service, repo);
    }

    // ── Conferred-Pro projection (ManagedByProTenantId) ──────────────────────

    private const string Owner = "99999999-9999-9999-9999-999999999999";

    private static (TenantConfigurationService service, Mock<IConfigRepository> repo, StubManagedTenantProIndex index) BuildProjecting(string? owner)
    {
        var repo = new Mock<IConfigRepository>();
        var index = new StubManagedTenantProIndex(id => string.Equals(id, TenantId, StringComparison.OrdinalIgnoreCase) ? owner : null);
        var service = new TenantConfigurationService(
            repo.Object, Mock.Of<ILogger<TenantConfigurationService>>(), new MemoryCache(new MemoryCacheOptions()), index);
        return (service, repo, index);
    }

    [Fact]
    public async Task Projection_IsAppliedOnMissAndOnCacheHit()
    {
        var (service, repo, _) = BuildProjecting(Owner);
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync(new TenantConfiguration { TenantId = TenantId });

        var first = await service.GetConfigurationIfExistsAsync(TenantId);
        var second = await service.GetConfigurationIfExistsAsync(TenantId); // cache hit

        Assert.Equal(Owner, first!.ManagedByProTenantId);
        Assert.Equal(Owner, second!.ManagedByProTenantId);
        repo.Verify(r => r.GetTenantConfigurationAsync(TenantId), Times.Once);
    }

    [Fact]
    public async Task Projection_FollowsTheIndex_NotTheCachedRow()
    {
        // The index answer changes (delegation ended) while the config row stays cached: the next
        // read must reflect the index, i.e. staleness is bounded by the INDEX, not by this cache.
        var repo = new Mock<IConfigRepository>();
        string? owner = Owner;
        var index = new StubManagedTenantProIndex(_ => owner);
        var service = new TenantConfigurationService(
            repo.Object, Mock.Of<ILogger<TenantConfigurationService>>(), new MemoryCache(new MemoryCacheOptions()), index);
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync(new TenantConfiguration { TenantId = TenantId });

        Assert.Equal(Owner, (await service.GetConfigurationAsync(TenantId)).ManagedByProTenantId);
        owner = null;
        Assert.Null((await service.GetConfigurationAsync(TenantId)).ManagedByProTenantId);
    }

    [Fact]
    public async Task Projection_CoversFreshAllAndPageReads()
    {
        var (service, repo, _) = BuildProjecting(Owner);
        TenantConfiguration Row() => new() { TenantId = TenantId };
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync(Row());
        repo.Setup(r => r.GetAllTenantConfigurationsAsync()).ReturnsAsync(new List<TenantConfiguration> { Row(), new() { TenantId = "other" } });
        repo.Setup(r => r.GetTenantConfigurationsPageAsync(It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync(new AutopilotMonitor.Shared.Pagination.RawPage<TenantConfiguration>(new List<TenantConfiguration> { Row() }, null));

        Assert.Equal(Owner, (await service.GetConfigurationFreshAsync(TenantId))!.ManagedByProTenantId);
        var all = await service.GetAllConfigurationsAsync();
        Assert.Equal(Owner, all.Single(c => c.TenantId == TenantId).ManagedByProTenantId);
        Assert.Null(all.Single(c => c.TenantId == "other").ManagedByProTenantId);
        var page = await service.GetConfigurationsPageAsync(10, null);
        Assert.Equal(Owner, page.Items.Single().ManagedByProTenantId);
    }

    [Fact]
    public async Task Projection_NeverAppliesToASynthesizedDefault()
    {
        // No row ⇒ the default is returned unprojected: a tenant without a configuration row can
        // never be Pro, whatever the index says (fail-closed).
        var (service, repo, _) = BuildProjecting(Owner);
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync((TenantConfiguration?)null);

        var config = await service.GetConfigurationAsync(TenantId);

        Assert.Null(config.ManagedByProTenantId);
    }

    [Fact]
    public async Task GetConfigurationAsync_NoRow_AnswersDefaults_ThatNoOtherReadTakesForARow()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync((TenantConfiguration?)null);

        var config = await service.GetConfigurationAsync(TenantId);

        Assert.Equal(TenantId, config.TenantId);
        Assert.Equal(TenantConfiguration.CreateDefault(TenantId).ManufacturerWhitelist, config.ManufacturerWhitelist);
        // A cached default would admit an unknown tenant at the agent gate for five minutes.
        Assert.Null(await service.GetConfigurationIfExistsAsync(TenantId));
        Assert.False((await service.TryGetConfigurationAsync(TenantId)).exists);
    }

    [Fact]
    public async Task GetConfigurationAsync_SeesARowCreatedAfterAMiss()
    {
        var (service, repo) = Build();
        TenantConfiguration? stored = null;
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync(() => stored);

        Assert.True(string.IsNullOrEmpty((await service.GetConfigurationAsync(TenantId)).DomainName));
        stored = new TenantConfiguration { TenantId = TenantId, DomainName = "contoso.com" }; // the first login, on another instance

        Assert.Equal("contoso.com", (await service.GetConfigurationAsync(TenantId)).DomainName);
    }

    [Fact]
    public async Task ThreeArgumentConstructor_ProjectsNobody()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId)).ReturnsAsync(new TenantConfiguration { TenantId = TenantId });

        Assert.Null((await service.GetConfigurationIfExistsAsync(TenantId))!.ManagedByProTenantId);
    }

    [Fact]
    public async Task GetConfigurationIfExistsAsync_StorageError_Propagates()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ThrowsAsync(new InvalidOperationException("throttled"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.GetConfigurationIfExistsAsync(TenantId));
    }

    [Fact]
    public async Task GetConfigurationIfExistsAsync_NoRow_ReturnsNull()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ReturnsAsync((TenantConfiguration?)null);

        Assert.Null(await service.GetConfigurationIfExistsAsync(TenantId));
    }

    [Fact]
    public async Task GetConfigurationIfExistsAsync_RowFound_ReturnsAndCaches()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ReturnsAsync(new TenantConfiguration { TenantId = TenantId });

        var first = await service.GetConfigurationIfExistsAsync(TenantId);
        var second = await service.GetConfigurationIfExistsAsync(TenantId);

        Assert.Equal(TenantId, first!.TenantId);
        Assert.Same(first, second);
        repo.Verify(r => r.GetTenantConfigurationAsync(TenantId), Times.Once);
    }

    [Fact]
    public async Task GetConfigurationIfExistsAsync_EmptyTenantId_ReturnsNull()
    {
        var (service, _) = Build();
        Assert.Null(await service.GetConfigurationIfExistsAsync(""));
    }

    [Fact]
    public async Task TryGetConfigurationAsync_StorageError_FailsSafe_ExistsFalse()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ThrowsAsync(new InvalidOperationException("throttled"));

        var (config, exists) = await service.TryGetConfigurationAsync(TenantId);

        Assert.False(exists);
        Assert.Equal(TenantId, config.TenantId); // fail-safe default, not a stored row
    }

    [Fact]
    public async Task TryGetConfigurationAsync_RowFound_ExistsTrue()
    {
        var (service, repo) = Build();
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ReturnsAsync(new TenantConfiguration { TenantId = TenantId });

        var (config, exists) = await service.TryGetConfigurationAsync(TenantId);

        Assert.True(exists);
        Assert.Equal(TenantId, config.TenantId);
    }

    // ── Write semantics: UpdateAsync is the write path (D-290). A storage failure propagates, and
    //    the cache is dropped on every attempt — success or failure — so no instance that was read
    //    before the write is served afterwards as if it were current.

    private static Mock<IConfigRepository> WithStoredRow(Mock<IConfigRepository> repo)
    {
        repo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ReturnsAsync(new TenantConfiguration { TenantId = TenantId, PlanTier = "community", UpdatedBy = "x" });
        repo.Setup(r => r.GetTenantConfigurationWithEtagAsync(TenantId))
            .ReturnsAsync((new TenantConfiguration { TenantId = TenantId, PlanTier = "community", UpdatedBy = "x" }, "etag"));
        return repo;
    }

    [Fact]
    public async Task UpdateAsync_StorageError_Propagates()
    {
        var (service, repo) = Build();
        WithStoredRow(repo).Setup(r => r.TryReplaceTenantConfigurationAsync(
                It.IsAny<TenantConfiguration>(), "etag", It.IsAny<string?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("throttled"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(TenantId, row => { row.PlanTier = "pro"; return true; }, "plan", "test"));
    }

    [Fact]
    public async Task UpdateAsync_FailedWrite_InvalidatesTheCache()
    {
        var (service, repo) = Build();
        WithStoredRow(repo).Setup(r => r.TryReplaceTenantConfigurationAsync(
                It.IsAny<TenantConfiguration>(), "etag", It.IsAny<string?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("throttled"));

        await service.GetConfigurationIfExistsAsync(TenantId); // prime cache
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(TenantId, row => { row.PlanTier = "pro"; return true; }, "plan", "test"));
        await service.GetConfigurationIfExistsAsync(TenantId); // must go back to storage

        repo.Verify(r => r.GetTenantConfigurationAsync(TenantId), Times.Exactly(2));
    }

    [Fact]
    public async Task UpdateAsync_Success_InvalidatesTheCache_AndNeverTouchesTheCachedInstance()
    {
        var (service, repo) = Build();
        WithStoredRow(repo).Setup(r => r.TryReplaceTenantConfigurationAsync(
                It.IsAny<TenantConfiguration>(), "etag", It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        var cached = await service.GetConfigurationIfExistsAsync(TenantId); // prime cache
        await service.UpdateAsync(TenantId, row => { row.PlanTier = "pro"; return true; }, "plan", "test");
        await service.GetConfigurationIfExistsAsync(TenantId); // must re-read after the write

        Assert.Equal("community", cached!.PlanTier);
        repo.Verify(r => r.GetTenantConfigurationAsync(TenantId), Times.Exactly(2));
    }
}
