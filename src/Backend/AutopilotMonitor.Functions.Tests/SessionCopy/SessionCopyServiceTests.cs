using System.Globalization;
using System.Net;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// What the copy refuses before it plans, what a dry run writes (nothing), and how a plan token is honoured: once,
/// only for the plan it was issued for, with the audit entry in the global partition only.
/// </summary>
public class SessionCopyServiceTests
{
    private const string SourceTenant = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string TargetTenant = "bbbbbbbb-0000-4000-8000-000000000002";
    private const string SourceSession = "cccccccc-0000-4000-8000-000000000003";
    private const string TokenSession = "dddddddd-0000-4000-8000-000000000004";
    private const string Actor = "ga@example.test";

    private static readonly DateTime Started = new(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    public static TheoryData<SessionCopyRequest, string> InvalidBodies => new()
    {
        { new SessionCopyRequest(), "targetTenantId is required" },
        { Body(b => b.TargetTenantId = "tatooine"), "targetTenantId is required" },
        { Body(b => b.SourceTenantId = "contoso"), "sourceTenantId must be a GUID" },
        { Body(b => { b.TimeShiftDays = 1; b.StartDate = "2026-01-01"; }), "not both" },
        { Body(b => b.TimeShiftDays = 4000), "timeShiftDays must be between" },
        { Body(b => b.StartDate = "01/02/2026"), "startDate must be a date" },
        { Body(b => b.PlanToken = "v1.abc"), "planToken is not a plan token" },
        { Body(b => b.Note = new string('n', SessionAnnotation.MaxNoteLength + 1)), "note is longer" },
        { Body(b => b.Replacements = new() { new() { From = "ab", To = "x" } }), "at least 3 characters" },
        { Body(b => b.Replacements = new() { new() { From = "abc", To = "x" }, new() { From = "ABC", To = "y" } }), "replaced twice" },
        { Body(b => b.Replacements = new() { new() { From = "abc", To = "x\n" } }), "control character" },
        { Body(b => b.NamePool = new()), "namePool needs between" },
        { Body(b => b.NamePool = new() { "ok.name", "bad name" }), "is no name for the pool" },
        { Body(b => b.NamePool = new() { "a.b", "A.B" }), "in namePool twice" },
        { Body(b => b.Geo = new SessionCopyGeo { City = "Munich", Region = "Bavaria", Country = "DEU" }), "two-letter country" },
        { Body(b => b.Geo = new SessionCopyGeo { City = "Munich", Region = "Bavaria", Country = "DE", Latitude = 91 }), "latitude between" },
    };

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public void A_body_the_copy_cannot_use_is_refused_before_any_read(SessionCopyRequest body, string expected)
    {
        Assert.Contains(expected, SessionCopyService.Validate(SourceSession, body));
    }

    [Fact]
    public void A_complete_body_is_valid_and_the_session_id_must_be_a_guid()
    {
        var body = Body(b =>
        {
            b.SourceTenantId = SourceTenant;
            b.StartDate = "2026-12-01";
            b.Replacements = new() { new() { From = "Contoso", To = "Tatooine" } };
            b.NamePool = new() { "leia.organa", "han.solo" };
            b.Geo = new SessionCopyGeo { City = "Munich", Region = "Bavaria", Country = "DE", Latitude = 48.1, Longitude = 11.6 };
            b.Note = "demo";
        });

        Assert.Null(SessionCopyService.Validate(SourceSession, body));
        Assert.Equal("sessionId must be a GUID.", SessionCopyService.Validate("session-1", body));
    }

    [Fact]
    public async Task A_session_the_tenant_lookup_does_not_know_is_not_found()
    {
        var f = new Fixture();
        f.Sessions.Setup(s => s.ResolveSessionTenantIdAsync(SourceSession)).ReturnsAsync((string?)null);

        var result = await f.CopyAsync(Body());

        Assert.Equal(HttpStatusCode.NotFound, result.Status);
        Assert.Contains("sourceTenantId", result.Hint);
    }

    [Theory]
    [InlineData(SourceTenant)]
    [InlineData(SourceSession)]
    [InlineData(TargetTenant)]
    public async Task Replacements_never_name_the_ids_the_copy_replaces_itself(string id)
    {
        var result = await new Fixture().CopyAsync(Body(b => b.Replacements = new() { new() { From = id.ToUpperInvariant(), To = "x-y-z" } }));

        Assert.Equal(HttpStatusCode.BadRequest, result.Status);
        Assert.Contains("must not name the tenant or session ids", result.Error);
    }

    [Fact]
    public async Task A_copy_into_another_tenant_always_replaces_identities()
    {
        var result = await new Fixture().CopyAsync(Body(b => b.Scrub = false));

        Assert.Equal(HttpStatusCode.BadRequest, result.Status);
    }

    [Fact]
    public async Task A_source_tenant_that_withdrew_detection_improvement_is_never_copied()
    {
        var f = new Fixture();
        f.SourceConfig.DetectionImprovementOptOut = true;

        var result = await f.CopyAsync(Body());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.Status);
        f.Manifests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_target_the_platform_does_not_know_is_not_found()
    {
        var f = new Fixture();
        f.Configs.Setup(c => c.GetTenantConfigurationAsync(TargetTenant)).ReturnsAsync((TenantConfiguration?)null);

        var result = await f.CopyAsync(Body());

        Assert.Equal(HttpStatusCode.NotFound, result.Status);
        Assert.Contains(TargetTenant, result.Error);
    }

    [Theory]
    [InlineData("InProgress")]
    [InlineData("Pending")]
    [InlineData("Stalled")]
    [InlineData("AwaitingUser")]
    public async Task A_session_that_still_moves_is_not_copied(string status)
    {
        var f = new Fixture();
        f.SessionRow["Status"] = status;

        var result = await f.CopyAsync(Body());

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        Assert.Contains(status, result.Error);
    }

    [Fact]
    public async Task A_session_being_deleted_is_not_copied()
    {
        var f = new Fixture();
        f.SessionRow["DeletionState"] = SessionDeletionState.Running;

        var result = await f.CopyAsync(Body());

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
    }

    [Fact]
    public async Task A_dry_run_writes_nothing_and_issues_a_token_for_a_clean_plan()
    {
        var f = new Fixture();

        var result = await f.CopyAsync(Body());

        var response = Assert.IsType<SessionCopyResponse>(result.Response);
        Assert.True(response.Outcome == SessionCopyOutcomes.Planned, response.Message + " " + string.Join(" | ", response.Blockers ?? new()));
        Assert.Matches("^v1\\." + response.NewSessionId + "\\.[0-9a-f]{64}$", response.PlanToken);
        Assert.Equal("tatooine.example", response.TargetDomain);
        Assert.True(response.Scrub);
        Assert.Equal(1, response.RowsByTable![Constants.TableNames.SessionTenantLookup]);
        f.Store.VerifyNoOtherCalls();
        f.Audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_dry_run_with_an_unresolved_value_is_blocked_and_gets_no_token()
    {
        var f = new Fixture { ProfileDomain = "contoso.onmicrosoft.com" };

        var result = await f.CopyAsync(Body());

        var response = Assert.IsType<SessionCopyResponse>(result.Response);
        Assert.Equal(SessionCopyOutcomes.Blocked, response.Outcome);
        Assert.Null(response.PlanToken);
        Assert.Contains(response.Unresolved!, u => u.Value == "contoso.onmicrosoft.com");
    }

    [Fact]
    public async Task A_token_whose_copy_exists_answers_already_copied_and_reads_nothing_else()
    {
        var f = new Fixture();
        f.Reader.Setup(r => r.GetSessionRowAsync(TargetTenant, TokenSession, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TableEntity(TargetTenant, TokenSession));

        var result = await f.CopyAsync(Body(b => b.PlanToken = Token(new string('0', 64))));

        var response = Assert.IsType<SessionCopyResponse>(result.Response);
        Assert.Equal((SessionCopyOutcomes.AlreadyCopied, TokenSession), (response.Outcome, response.NewSessionId));
        f.Manifests.VerifyNoOtherCalls();
        f.Store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_token_whose_copy_is_running_or_was_deleted_is_refused()
    {
        var running = new Fixture();
        running.Reader.Setup(r => r.GetEntityOrNullAsync(Constants.TableNames.EventSessionIndex, TargetTenant, TokenSession, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TableEntity(TargetTenant, TokenSession));
        var deleted = new Fixture();
        deleted.Reader.Setup(r => r.GetActiveSessionTombstoneAsync(TargetTenant, TokenSession, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TableEntity(TargetTenant, TokenSession));

        var whileRunning = await running.CopyAsync(Body(b => b.PlanToken = Token(new string('0', 64))));
        var afterDelete = await deleted.CopyAsync(Body(b => b.PlanToken = Token(new string('0', 64))));

        Assert.Equal(HttpStatusCode.Conflict, whileRunning.Status);
        Assert.Contains("running or was interrupted", whileRunning.Error);
        Assert.Equal(HttpStatusCode.Conflict, afterDelete.Status);
        Assert.Contains("was deleted", afterDelete.Error);
    }

    [Fact]
    public async Task A_token_for_another_plan_writes_nothing()
    {
        var f = new Fixture();
        var dryRun = (await f.CopyAsync(Body())).Response!;

        var changedBody = await f.CopyAsync(Body(b => { b.PlanToken = dryRun.PlanToken; b.Note = "added after the dry run"; }));
        var forgedToken = await f.CopyAsync(Body(b => b.PlanToken = Token(new string('0', 64))));

        Assert.Equal(HttpStatusCode.Conflict, changedBody.Status);
        Assert.Equal(HttpStatusCode.Conflict, forgedToken.Status);
        Assert.Contains("does not match", forgedToken.Error);
        f.Store.VerifyNoOtherCalls();
        f.Audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_token_of_the_dry_run_writes_the_copy_and_audits_in_the_global_partition_only()
    {
        var f = new Fixture();
        var dryRun = (await f.CopyAsync(Body())).Response!;
        // The provenance note is a row of the copy too: the message, the table counts and the audit agree.
        var rows = dryRun.RowsByTable!.Values.Sum().ToString(CultureInfo.InvariantCulture);
        Assert.Contains("would write " + rows + " rows", dryRun.Message, StringComparison.Ordinal);

        var result = await f.CopyAsync(Body(b => b.PlanToken = dryRun.PlanToken));

        var response = Assert.IsType<SessionCopyResponse>(result.Response);
        Assert.Equal((SessionCopyOutcomes.Copied, dryRun.NewSessionId), (response.Outcome, response.NewSessionId));
        Assert.Null(response.PlanToken);
        f.Store.Verify(s => s.InsertEntityAsync(Constants.TableNames.EventSessionIndex,
            It.Is<TableEntity>(e => e.PartitionKey == TargetTenant && e.RowKey == dryRun.NewSessionId), It.IsAny<CancellationToken>()), Times.Once);
        f.Store.Verify(s => s.InsertEntityAsync(Constants.TableNames.SessionAnnotations,
            It.Is<TableEntity>(e => e.PartitionKey == TargetTenant
                                    && e.RowKey == dryRun.NewSessionId + "_" + AnnotationLanes.GlobalAdmin
                                    && ((string)e["Note"]).StartsWith("copy: source=" + SourceTenant + "/" + SourceSession + " at=", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
        f.Audit.Verify(a => a.LogAuditEntryAsync(Constants.AuditGlobalTenantId, SessionCopyService.AuditAction, "Session",
            dryRun.NewSessionId, Actor, It.Is<Dictionary<string, string>>(d => d["sourceSessionId"] == SourceSession && d["targetTenantId"] == TargetTenant && d["rows"] == rows)),
            Times.Once);
        f.Audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_source_session_too_large_to_build_in_memory_answers_413_and_writes_nothing()
    {
        var f = new Fixture();
        f.Manifests.Setup(m => m.BuildAsync(SourceTenant, SourceSession, It.IsAny<string>(), It.IsAny<DeletionActor>(),
                It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ThrowsAsync(new DeletionManifestTooLargeException(SourceTenant, SourceSession, budgetBytes: 1));

        var result = await f.CopyAsync(Body());

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, Constants.ApiErrorCodes.PayloadTooLarge), (result.Status, result.ErrorCode));
        f.Store.VerifyNoOtherCalls();
    }

    // ---------------------------------------------------------------- fixture

    private static SessionCopyRequest Body(Action<SessionCopyRequest>? edit = null)
    {
        var body = new SessionCopyRequest { TargetTenantId = TargetTenant };
        edit?.Invoke(body);
        return body;
    }

    private static string Token(string fingerprint) => "v1." + TokenSession + "." + fingerprint;

    private sealed class Fixture
    {
        public Mock<ISessionDeletionInventoryReader> Reader { get; } = new();
        public Mock<DeletionManifestBuilder> Manifests { get; }
        public Mock<ISessionCopyStore> Store { get; } = new();
        public Mock<IConfigRepository> Configs { get; } = new();
        public Mock<ISessionRepository> Sessions { get; } = new();
        public Mock<IMaintenanceRepository> Audit { get; } = new();
        public TenantConfiguration SourceConfig { get; } = new() { TenantId = SourceTenant, DomainName = "contoso.com" };
        public TableEntity SessionRow { get; }

        /// <summary>The tenant domain the session's Autopilot profile names.</summary>
        public string ProfileDomain { get; init; } = "contoso.com";

        public Fixture()
        {
            var indexRowKey = RowKeyCodec.InvertedTicks(Started) + "_" + SourceSession;
            SessionRow = new TableEntity(SourceTenant, SourceSession)
            {
                ["SessionId"] = SourceSession, ["TenantId"] = SourceTenant, ["Status"] = "Succeeded", ["DeletionState"] = "None",
                ["DeviceName"] = "CX-LAPTOP-0042", ["StartedAt"] = Started, ["LastIngestAt"] = Started.AddHours(1), ["IndexRowKey"] = indexRowKey,
            };
            Manifests = new Mock<DeletionManifestBuilder>(Reader.Object);
            Sessions.Setup(s => s.ResolveSessionTenantIdAsync(SourceSession)).ReturnsAsync(SourceTenant);
            Configs.Setup(c => c.GetTenantConfigurationAsync(SourceTenant)).ReturnsAsync(SourceConfig);
            Configs.Setup(c => c.GetTenantConfigurationAsync(TargetTenant))
                .ReturnsAsync(new TenantConfiguration { TenantId = TargetTenant, DomainName = "tatooine.example" });
            Reader.Setup(r => r.GetSessionRowAsync(SourceTenant, SourceSession, It.IsAny<CancellationToken>())).ReturnsAsync(() => SessionRow);
            Manifests.Setup(m => m.BuildAsync(SourceTenant, SourceSession, It.IsAny<string>(), It.IsAny<DeletionActor>(),
                    It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
                .ReturnsAsync(() => SourceManifest(indexRowKey));
            Manifests.Setup(m => m.BuildAsync(TargetTenant, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DeletionActor>(),
                    It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
                .ReturnsAsync(new DeletionManifest { TenantId = TargetTenant });
        }

        public Task<SessionCopyResult> CopyAsync(SessionCopyRequest body)
            => new SessionCopyService(Manifests.Object, Reader.Object, Store.Object, Configs.Object, Sessions.Object, Audit.Object,
                    NullLogger<SessionCopyService>.Instance, () => Now)
                .CopyAsync(SourceSession, body, Actor, CancellationToken.None);

        private DeletionManifest SourceManifest(string indexRowKey)
        {
            var profile = new TableEntity(SourceTenant + "_" + SourceSession, Started.AddMinutes(1).ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "_0000000001")
            {
                ["EventId"] = "eeeeeeee-0000-4000-8000-000000000001", ["EventType"] = "autopilot_profile",
                ["DataJson"] = "{\"CloudAssignedTenantDomain\":\"" + ProfileDomain + "\"}", ["Message"] = "Profile for jdoe@contoso.com",
            };
            var handle = new TableEntity(SourceTenant, SourceSession) { ["LastIngestAt"] = Started.AddHours(1), ["EventCount"] = 1 };
            var index = TableEntityDumpConverter.MapEntityToDump(new TableEntity(SourceTenant, indexRowKey) { ["SessionId"] = SourceSession });
            index.Table = Constants.TableNames.SessionsIndex;
            var session = TableEntityDumpConverter.MapEntityToDump(SessionRow);
            session.Table = Constants.TableNames.Sessions;
            return new DeletionManifest
            {
                TenantId = SourceTenant,
                SessionId = SourceSession,
                Steps =
                {
                    new DeletionStep { Order = 1, Table = Constants.TableNames.Events, Class = DeletionStepClass.PkBySession, Rows = { TableEntityDumpConverter.MapEntityToDump(profile) } },
                    new DeletionStep { Order = 6, Table = Constants.TableNames.EventSessionIndex, Class = DeletionStepClass.PkRkExact, Rows = { TableEntityDumpConverter.MapEntityToDump(handle) } },
                    new DeletionStep { Order = 18, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final, Rows = { index, session } },
                },
            };
        }
    }
}
