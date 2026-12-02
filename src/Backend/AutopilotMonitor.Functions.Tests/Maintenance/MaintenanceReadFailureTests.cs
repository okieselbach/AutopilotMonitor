using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// The reads the maintenance tasks rely on are fail-loud (D-460): a storage failure reaches the task, which then fails
/// or ends partial instead of succeeding over an empty list. The portal's date-range readers over the same query keep
/// degrading to an empty list.
/// </summary>
public class MaintenanceReadFailureTests
{
    private static readonly DateTime Start = new(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
    private const string TenantId = "11111111-1111-1111-1111-111111111111";

    private static Mock<TableClient> FailingTable()
    {
        var table = new Mock<TableClient>();
        table.Setup(t => t.QueryAsync<TableEntity>(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Throws(new RequestFailedException(503, "server busy"));
        return table;
    }

    private static TableStorageService Storage(Func<string, TableClient> tables)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(It.IsAny<string>())).Returns<string>(tables);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    private static TableStorageService StorageWhoseQueriesFail()
    {
        var table = FailingTable().Object;
        return Storage(_ => table);
    }

    [Fact]
    public async Task The_maintenance_window_throws_where_the_date_range_read_degrades_to_empty()
    {
        var storage = StorageWhoseQueriesFail();

        await Assert.ThrowsAsync<RequestFailedException>(() => storage.GetMaintenanceWindowSessionsAsync(Start, End));
        Assert.Empty(await storage.GetSessionsByDateRangeAsync(Start, End));
    }

    [Fact]
    public async Task The_maintenance_date_range_throws_for_one_tenant_too()
    {
        var storage = StorageWhoseQueriesFail();

        await Assert.ThrowsAsync<RequestFailedException>(() => storage.GetSessionsByDateRangeForMaintenanceAsync(Start, End, TenantId));
        Assert.Empty(await storage.GetSessionsByDateRangeAsync(Start, End, TenantId));
    }

    [Fact]
    public async Task The_tenant_list_throws_instead_of_coming_back_empty()
        => await Assert.ThrowsAsync<RequestFailedException>(() => StorageWhoseQueriesFail().GetAllTenantIdsAsync());

    [Fact]
    public async Task The_device_histories_of_a_tenant_throw_instead_of_coming_back_empty()
        => await Assert.ThrowsAsync<RequestFailedException>(() => StorageWhoseQueriesFail().GetDeviceHistoriesByTenantAsync(TenantId));

    [Fact]
    public async Task The_index_backfill_throws_when_the_scan_fails()
        => await Assert.ThrowsAsync<RequestFailedException>(() => StorageWhoseQueriesFail().BackfillSessionIndexAsync());

    [Fact]
    public async Task The_index_backfill_counts_an_entry_it_could_not_write()
    {
        var unindexed = new TableEntity(TenantId, "22222222-2222-2222-2222-222222222222")
        {
            ["StartedAt"] = new DateTimeOffset(Start),
        };
        var sessions = new Mock<TableClient>();
        sessions.Setup(t => t.QueryAsync<TableEntity>(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncPageable<TableEntity>.FromPages(new[] { Page<TableEntity>.FromValues(new[] { unindexed }, null, Mock.Of<Response>()) }));
        var index = new Mock<TableClient>();
        index.Setup(t => t.UpsertEntityAsync(It.IsAny<TableEntity>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "server busy"));
        var storage = Storage(name => name == Constants.TableNames.SessionsIndex ? index.Object : sessions.Object);

        var (indexed, failed) = await storage.BackfillSessionIndexAsync();

        Assert.Equal(0, indexed);
        Assert.Equal(1, failed);
    }
}
