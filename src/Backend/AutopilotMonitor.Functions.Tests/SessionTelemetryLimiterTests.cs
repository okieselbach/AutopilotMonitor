using Azure.Data.Tables;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The per-session ceiling on stored telemetry: how much of an upload fits, that the count is taken
/// before anything is stored and survives other writers of the row, and that the operator hears of
/// the ceiling once.
/// </summary>
public class SessionTelemetryLimiterTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string SessionId = "22222222-2222-2222-2222-222222222222";

    private const int Max = SessionTelemetryLimiter.MaxRowsPerTable;
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    // events, signals and transitions stored so far; the upload brings 10 of each
    [InlineData(0, 0, 0, 10, 10, 10)]
    [InlineData(Max - 10, Max - 10, Max - 10, 10, 10, 10)]
    [InlineData(0, Max - 4, 0, 10, 4, 10)]
    [InlineData(0, 0, Max, 10, 10, 0)]
    [InlineData(Max + 500, 0, 0, 0, 10, 10)]
    public void Each_table_has_its_own_ceiling(int events, int signals, int transitions, int expectedEvents, int expectedSignals, int expectedTransitions)
    {
        var row = Row(r =>
        {
            r["EventCount"] = events;
            r[SessionTelemetryLimiter.SignalCountColumn] = signals;
            r[SessionTelemetryLimiter.TransitionCountColumn] = transitions;
        });

        var (admitted, _) = SessionTelemetryLimiter.Decide(row, new SessionTelemetryUpload(10, 10, 10, PayloadBytes: 1000), Now);

        Assert.Equal(new SessionTelemetryAdmission(expectedEvents, expectedSignals, expectedTransitions), admitted);
    }

    [Fact]
    public void An_upload_within_the_ceiling_only_moves_the_counters_it_adds_to()
    {
        var row = Row(r => { r["EventCount"] = 40; r[SessionTelemetryLimiter.PayloadBytesColumn] = 500L; });

        var (_, update) = SessionTelemetryLimiter.Decide(row, new SessionTelemetryUpload(0, 3, 0, PayloadBytes: 70), Now);

        Assert.Equal(3, update!.GetInt32(SessionTelemetryLimiter.SignalCountColumn));
        Assert.Equal(570L, update.GetInt64(SessionTelemetryLimiter.PayloadBytesColumn));
        Assert.Equal(2, update.Count);
    }

    [Fact]
    public void Events_admitted_but_not_stored_yet_count_like_stored_ones()
    {
        // The event pipeline raises EventCount after storing; a parallel upload must not see the gap.
        var row = Row(r => { r["EventCount"] = 100; r[SessionTelemetryLimiter.AdmittedEventCountColumn] = Max - 1; });

        var (admitted, update) = SessionTelemetryLimiter.Decide(row, new SessionTelemetryUpload(5, 0, 0, PayloadBytes: 1), Now);

        Assert.Equal(1, admitted.Events);
        Assert.Equal(Max, update!.GetInt32(SessionTelemetryLimiter.AdmittedEventCountColumn));
    }

    [Fact]
    public void Few_large_rows_reach_the_ceiling_by_their_size()
    {
        var row = Row(r => r[SessionTelemetryLimiter.PayloadBytesColumn] = SessionTelemetryLimiter.MaxPayloadBytes);

        var (admitted, update) = SessionTelemetryLimiter.Decide(row, new SessionTelemetryUpload(1, 1, 1, PayloadBytes: 1), Now);

        Assert.Equal(new SessionTelemetryAdmission(0, 0, 0), admitted);
        Assert.Equal(Now, update!.GetDateTime(SessionTelemetryLimiter.CeilingReachedAtColumn));
    }

    [Fact]
    public void A_session_at_its_ceiling_costs_no_further_writes()
    {
        var row = Row(r =>
        {
            r[SessionTelemetryLimiter.SignalCountColumn] = Max;
            r[SessionTelemetryLimiter.CeilingReachedAtColumn] = new DateTimeOffset(Now);
        });

        var (admitted, update) = SessionTelemetryLimiter.Decide(row, new SessionTelemetryUpload(0, 5, 0, PayloadBytes: 1), Now);

        Assert.Equal(0, admitted.Signals);
        Assert.Null(update);
    }

    [Fact]
    public async Task Another_writer_in_between_makes_the_count_start_from_the_fresh_row()
    {
        var harness = new Harness();
        var guardRow = harness.GuardRow();
        harness.Sessions.MergeFromOutside(Row(r => r[SessionTelemetryLimiter.SignalCountColumn] = Max - 3));

        var admission = await harness.Sut.AdmitAsync(TenantId, SessionId, guardRow, new SessionTelemetryUpload(0, 10, 0, 100));

        Assert.Equal(3, admission!.Value.Signals);
        Assert.Equal(Max, harness.Sessions[TenantId, SessionId].GetInt32(SessionTelemetryLimiter.SignalCountColumn));
    }

    [Fact]
    public async Task A_row_that_never_holds_still_admits_nothing()
    {
        var harness = new Harness();
        harness.Sessions.BeforeUpdate = () => harness.Sessions.MergeFromOutside(Row(r => r["CurrentPhase"] = 1));

        var admission = await harness.Sut.AdmitAsync(TenantId, SessionId, harness.GuardRow(), new SessionTelemetryUpload(0, 10, 0, 100));

        Assert.Null(admission);
        Assert.Equal(0, harness.Sessions.Updates);
    }

    [Fact]
    public async Task The_ceiling_is_reported_once_per_session()
    {
        var harness = new Harness(r => r[SessionTelemetryLimiter.TransitionCountColumn] = Max - 1);

        for (var i = 0; i < 3; i++)
            await harness.Sut.AdmitAsync(TenantId, SessionId, harness.GuardRow(), new SessionTelemetryUpload(0, 0, 5, 100));

        var reported = Assert.Single(harness.OpsEvents);
        Assert.Equal(OpsEventTypes.SessionTelemetryCeilingReached, reported.EventType);
        Assert.Equal(TenantId, reported.TenantId);
        Assert.Contains(SessionId, reported.Message);
        Assert.Equal(1, harness.Sessions.Updates);
    }

    [Fact]
    public void The_guard_row_carries_every_column_the_limiter_reads()
        => Assert.Empty(SessionTelemetryLimiter.Columns.Except(SessionRowProjections.GuardRow));

    private static TableEntity Row(Action<TableEntity>? configure = null)
    {
        var row = new TableEntity(TenantId, SessionId);
        configure?.Invoke(row);
        return row;
    }

    private sealed class Harness
    {
        public Harness(Action<TableEntity>? configure = null)
        {
            Sessions = new InMemoryTable(Row(configure));
            var service = new Mock<TableServiceClient>();
            service.Setup(s => s.GetTableClient(Constants.TableNames.Sessions)).Returns(Sessions.Client);
            Sut = new SessionTelemetryLimiter(
                new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance),
                TestNotifications.CapturingOpsEvents(OpsEvents), NullLogger<SessionTelemetryLimiter>.Instance);
        }

        public InMemoryTable Sessions { get; }
        public List<OpsEventEntry> OpsEvents { get; } = new();
        public SessionTelemetryLimiter Sut { get; }

        public TableEntity GuardRow() => Sessions[TenantId, SessionId];
    }
}
