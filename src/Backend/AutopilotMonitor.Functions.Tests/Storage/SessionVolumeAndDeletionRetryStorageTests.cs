using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The Sessions-row columns of the telemetry ceiling and of a failed deletion snapshot against real
/// Table Storage semantics: the detection filter over columns most rows do not have, the counting
/// under parallel uploads, and the skip of a session that waits after a failure.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionVolumeAndDeletionRetryStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Quiet = "11111111-1111-4111-8111-111111111111";
    private const string ManySignals = "22222222-2222-4222-8222-222222222222";
    private const string ManyTransitions = "33333333-3333-4333-8333-333333333333";
    private const string ManyEvents = "44444444-4444-4444-8444-444444444444";

    [Theory, AzuriteStore]
    public async Task The_runaway_scan_finds_a_session_by_any_of_its_three_tables(string store)
    {
        _ = store;
        await using var tables = await CreateAsync();
        // The quiet session predates the counters: its row has neither column.
        await AddAsync(tables, Quiet, ("EventCount", 10));
        await AddAsync(tables, ManySignals, ("EventCount", 0), (SessionTelemetryLimiter.SignalCountColumn, 2001));
        await AddAsync(tables, ManyTransitions, (SessionTelemetryLimiter.TransitionCountColumn, 2002));
        await AddAsync(tables, ManyEvents, ("EventCount", 2003), (SessionTelemetryLimiter.SignalCountColumn, 5));

        var found = await Storage(tables).GetRunawaySessionCandidatesAsync(Tenant, 2000);

        Assert.Equal(
            new[] { (ManySignals, 0, 2001, 0), (ManyTransitions, 0, 0, 2002), (ManyEvents, 2003, 5, 0) },
            found.Select(c => (c.Session.SessionId, c.Session.EventCount, c.SignalCount, c.TransitionCount)));
    }

    [Theory, AzuriteStore]
    public async Task Parallel_uploads_together_stay_below_the_ceiling(string store)
    {
        _ = store;
        await using var tables = await CreateAsync();
        const int Free = 25;
        await AddAsync(tables, ManySignals,
            (SessionTelemetryLimiter.SignalCountColumn, SessionTelemetryLimiter.MaxRowsPerTable - Free));
        var storage = Storage(tables);
        var guardRow = await storage.GetSessionRowAsync(Tenant, ManySignals);
        var sut = new SessionTelemetryLimiter(
            storage, TestNotifications.CapturingOpsEvents(new()), NullLogger<SessionTelemetryLimiter>.Instance);

        // All of them decide on the same stale row first.
        var admissions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            sut.AdmitAsync(Tenant, ManySignals, guardRow!, new SessionTelemetryUpload(0, 10, 0, 100))));

        // One that lost every race is not stored and comes back; the rest share what was free.
        var admitted = admissions.Sum(a => a?.Signals ?? 0);
        Assert.InRange(admitted, 10, Free);
        var row = await storage.GetSessionRowAsync(Tenant, ManySignals);
        Assert.Equal(SessionTelemetryLimiter.MaxRowsPerTable - Free + admitted, row!.GetInt32(SessionTelemetryLimiter.SignalCountColumn));
    }

    [Theory, AzuriteStore]
    public async Task A_failed_snapshot_clears_the_lock_and_keeps_the_session_out_of_the_retention_batch(string store)
    {
        _ = store;
        await using var tables = await CreateAsync();
        await AddAsync(tables, ManyEvents, ("DeletionState", SessionDeletionState.Preparing), ("PendingDeletionManifestId", "M-1"));
        await AddAsync(tables, Quiet);
        var storage = Storage(tables);
        var before = DateTime.UtcNow.AddSeconds(-1);

        Assert.Equal(1, await storage.ReleaseFailedPreparingAsync(Tenant, ManyEvents, "M-1", "IOException: x"));

        var row = await storage.GetSessionRowAsync(Tenant, ManyEvents);
        Assert.Equal(SessionDeletionState.None, row!.GetString("DeletionState"));
        // A merge ignores null, so the lock columns only go away with a replace.
        Assert.True(string.IsNullOrEmpty(row.GetString("PendingDeletionManifestId")));
        Assert.InRange(
            (await storage.GetSessionDeletionRetryAtAsync(Tenant, ManyEvents, SessionDeletionBackoff.Retention))!.Value,
            before + SessionDeletionBackoff.Retention.First, DateTime.UtcNow + SessionDeletionBackoff.Retention.First);
        Assert.Null(await storage.GetSessionDeletionRetryAtAsync(Tenant, Quiet, SessionDeletionBackoff.Retention));

        var deletable = await storage.GetSessionsOlderThanAsync(Tenant, DateTime.UtcNow.AddDays(-30), maxResults: 1, onlyDeletable: true);
        Assert.Equal(new[] { Quiet }, deletable.Select(s => s.SessionId));
        var all = await storage.GetSessionsOlderThanAsync(Tenant, DateTime.UtcNow.AddDays(-30));
        Assert.Equal(2, all.Count);
    }

    private static Task<AzuriteTables> CreateAsync() => AzuriteTables.CreateAsync(new[] { Constants.TableNames.Sessions });

    private static TableStorageService Storage(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.Sessions)).Returns(tables[Constants.TableNames.Sessions]);
        return new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);
    }

    private static Task AddAsync(AzuriteTables tables, string sessionId, params (string Column, object Value)[] columns)
    {
        var row = new TableEntity(Tenant, sessionId)
        {
            ["Status"] = "InProgress", ["StartedAt"] = new DateTimeOffset(DateTime.UtcNow.AddDays(-100)),
        };
        foreach (var (column, value) in columns) row[column] = value;
        return tables[Constants.TableNames.Sessions].AddEntityAsync(row);
    }
}
