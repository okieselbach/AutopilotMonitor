using System.Net;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// POST maintenance/entra-tenant-check, the Ops › Maintenance button (D-453): answers the counts of one check
/// over every tenant, and 409 while a check already runs on this instance.
/// </summary>
public class CheckEntraTenantsFunctionTests
{
    private const string Known = "11111111-1111-1111-1111-111111111111";
    private const string Unknown = "22222222-2222-2222-2222-222222222222";

    private readonly Mock<IConfigRepository> _repo = new();
    private readonly Mock<TenantConfigurationService> _configs;
    private readonly Mock<IEntraTenantRegionLookup> _lookup = new();
    private readonly TenantRegionMaintenance _maintenance;
    private readonly CheckEntraTenantsFunction _sut;

    public CheckEntraTenantsFunctionTests()
    {
        _configs = new Mock<TenantConfigurationService>(
            _repo.Object, Mock.Of<ILogger<TenantConfigurationService>>(), Mock.Of<IMemoryCache>())
        { CallBase = false };
        var rows = new[] { TenantConfiguration.CreateDefault(Known), TenantConfiguration.CreateDefault(Unknown) };
        _repo.Setup(r => r.GetAllTenantConfigurationsAsync())
            .ReturnsAsync(() => rows.Select(ConfigRepoMockExtensions.Clone).ToList());
        foreach (var row in rows)
            _configs.StubWrites(row.TenantId, ConfigRepoMockExtensions.Clone(row));
        _lookup.Setup(x => x.LookupAsync(Known, It.IsAny<CancellationToken>()))
            .ReturnsAsync(EntraTenantRegionLookupResult.Found(new EntraTenantRegion("EU", null)));
        _lookup.Setup(x => x.LookupAsync(Unknown, It.IsAny<CancellationToken>()))
            .ReturnsAsync(EntraTenantRegionLookupResult.NotFound("HTTP 400 AADSTS90002"));

        _maintenance = new TenantRegionMaintenance(
            _repo.Object, _configs.Object, _lookup.Object, NullLogger<TenantRegionMaintenance>.Instance);
        _sut = new CheckEntraTenantsFunction(_maintenance, telemetryClient: null, NullLogger<CheckEntraTenantsFunction>.Instance);
    }

    [Fact]
    public async Task Answers_the_counts_of_the_check()
    {
        var response = await _sut.Run(EndpointHarness.Request(Known).Req);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = OperatorCall.BodyOf(response);
        Assert.Equal(2, body.GetProperty("checked").GetInt32());
        Assert.Equal(1, body.GetProperty("found").GetInt32());
        Assert.Equal(1, body.GetProperty("notFound").GetInt32());
        Assert.Equal(1, body.GetProperty("newlyNotFound").GetInt32());
        Assert.Equal(0, body.GetProperty("failed").GetInt32());
        Assert.Equal(0, body.GetProperty("unchecked").GetInt32());
    }

    [Fact]
    public async Task Answers_409_while_a_check_runs_on_this_instance()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource<EntraTenantRegionLookupResult>();
        _lookup.Setup(x => x.LookupAsync(Known, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                entered.TrySetResult();
                return release.Task;
            });

        var first = _maintenance.CheckAllTenantsAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var response = await _sut.Run(EndpointHarness.Request(Known).Req);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        release.SetResult(EntraTenantRegionLookupResult.Found(new EntraTenantRegion("EU", null)));
        Assert.NotNull(await first);
    }
}
