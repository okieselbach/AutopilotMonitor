using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Functions.Services.SessionExport;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Diagnostics;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.SessionExport;

/// <summary>
/// The session export routes without storage: the ticket goes only to a Global Admin and only for a session of the
/// caller's own tenant, never without its audit entry; the download opens only with an export ticket that has not
/// expired, and answers for a session that is gone or being deleted.
/// </summary>
public class SessionExportFunctionTests
{
    private const string HomeTenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenant = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";
    private const string Session = "0b6f7a37-1111-4d61-9c93-0aa111111111";
    private const string GaUpn = "ga@contoso.com";

    // ---------------------------------------------------------------- ticket

    [Fact]
    public async Task A_global_admin_gets_a_ticket_for_a_session_of_the_own_tenant_after_its_audit_entry()
    {
        var reader = Reader(HomeTenant, SessionRow("Succeeded"));
        var audit = Audit(recorded: true);

        var response = await RunTicket(reader, audit, GlobalAdmin(), Session.ToUpperInvariant());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HomeTenant, EndpointHarness.Text(response, "tenantId"));
        Assert.Equal(Session, EndpointHarness.Text(response, "sessionId"));
        Assert.Equal($"session-export_{Session}.json.gz", EndpointHarness.Text(response, "fileName"));
        var url = EndpointHarness.Text(response, "url")!;
        Assert.StartsWith("/api/global/session-exports/download?t=", url);

        var ticket = Uri.UnescapeDataString(url["/api/global/session-exports/download?t=".Length..]);
        Assert.True(DiagnosticsDownloadTicket.TryDecode(ticket, out var tenant, out var session, out _, out var reason,
            purpose: DiagnosticsDownloadTicket.SessionExportPurpose), reason);
        Assert.Equal((HomeTenant, Session), (tenant, session));

        audit.Verify(a => a.LogAuditEntryAsync(Constants.AuditGlobalTenantId, SessionExportService.AuditAction, "Session", Session, GaUpn,
            It.Is<Dictionary<string, string>>(d => d["tenantId"] == HomeTenant && d["sessionId"] == Session && d["status"] == "Succeeded")),
            Times.Once);
    }

    [Fact]
    public async Task A_session_of_another_tenant_is_never_read_and_answers_404_with_the_copy_hint()
    {
        var reader = Reader(OtherTenant, SessionRow("Succeeded"));
        var audit = Audit(recorded: true);

        var response = await RunTicket(reader, audit, GlobalAdmin(), Session);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("manage_session(action=\"copy\")", EndpointHarness.Text(response, "hint"));
        reader.Verify(r => r.GetSessionRowAsync(It.Is<string>(t => t != HomeTenant), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_session_being_deleted_answers_409_without_a_ticket()
    {
        var row = SessionRow("Succeeded");
        row["DeletionState"] = SessionDeletionState.Running;
        var audit = Audit(recorded: true);

        var response = await RunTicket(Reader(HomeTenant, row), audit, GlobalAdmin(), Session);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_session_id_that_is_no_guid_answers_400()
    {
        var reader = Reader(HomeTenant, SessionRow("Succeeded"));

        var response = await RunTicket(reader, Audit(recorded: true), GlobalAdmin(), "not-a-session");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_caller_without_the_global_admin_role_gets_403_also_when_viewing_a_tenant()
    {
        var reader = Reader(HomeTenant, SessionRow("Succeeded"));
        var tenantAdmin = new RequestContext
        {
            TenantId = HomeTenant, TargetTenantId = HomeTenant, UserPrincipalName = "admin@contoso.com",
            IsTenantAdmin = true, UserRole = Constants.TenantRoles.Admin,
        };
        // View as: the middleware decides over an emulated member, so the context carries no Global Admin role.
        var viewing = new RequestContext
        {
            TenantId = OtherTenant, TargetTenantId = OtherTenant, UserPrincipalName = GaUpn,
            UserRole = Constants.TenantRoles.Admin, ViewAs = new ViewAsContext(HomeTenant, "Admin"),
        };

        Assert.Equal(HttpStatusCode.Forbidden, (await RunTicket(reader, Audit(recorded: true), tenantAdmin, Session)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RunTicket(reader, Audit(recorded: true), viewing, Session)).StatusCode);
        reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_failed_audit_entry_issues_no_ticket()
    {
        var response = await RunTicket(Reader(HomeTenant, SessionRow("Succeeded")), Audit(recorded: false), GlobalAdmin(), Session);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Null(EndpointHarness.Text(response, "url"));
        Assert.Equal("60", Assert.Single(response.Headers.GetValues("Retry-After")));
    }

    // ---------------------------------------------------------------- download

    [Fact]
    public async Task A_ticket_of_another_download_surface_does_not_open_the_export()
    {
        var builder = Builder(SessionRow("Succeeded"));
        var diagnostics = DiagnosticsDownloadTicket.Encode(HomeTenant, Session, "Hosted");
        var report = DiagnosticsDownloadTicket.Encode(HomeTenant, Session, "SessionReports",
            purpose: DiagnosticsDownloadTicket.SessionReportPurpose);

        Assert.Equal(HttpStatusCode.Unauthorized, (await RunDownload(builder, diagnostics)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RunDownload(builder, report)).StatusCode);
        builder.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_expired_export_ticket_is_refused()
    {
        var builder = Builder(SessionRow("Succeeded"));
        var expired = DiagnosticsDownloadTicket.Encode(HomeTenant, Session, SessionExportTicketFunction.DestinationLabel,
            DateTimeOffset.UtcNow - DiagnosticsDownloadTicket.DefaultTtl - TimeSpan.FromMinutes(1),
            DiagnosticsDownloadTicket.SessionExportPurpose);

        Assert.Equal(HttpStatusCode.Unauthorized, (await RunDownload(builder, expired)).StatusCode);
        builder.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_session_deleted_after_the_ticket_answers_404()
    {
        var response = await RunDownload(Builder(sessionRow: null), ExportTicket());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_session_being_deleted_at_download_time_answers_409()
    {
        var row = SessionRow("Succeeded");
        row["DeletionState"] = SessionDeletionState.Queued;

        var response = await RunDownload(Builder(row), ExportTicket());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task A_session_too_large_to_build_in_memory_answers_413()
    {
        var builder = Builder(sessionRow: null);
        builder.Setup(b => b.BuildAsync(HomeTenant, Session, It.IsAny<string>(), It.IsAny<DeletionActor>(),
                It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ThrowsAsync(new DeletionManifestTooLargeException(HomeTenant, Session, budgetBytes: 1));

        var response = await RunDownload(builder, ExportTicket());

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.PayloadTooLarge, EndpointHarness.ErrorCode(response));
    }

    [Fact]
    public async Task The_download_is_a_gzip_attachment_named_after_the_session()
    {
        var response = await RunDownload(Builder(SessionRow("Succeeded")), ExportTicket());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/gzip", Assert.Single(response.Headers.GetValues("Content-Type")));
        Assert.Equal($"attachment; filename=\"session-export_{Session}.json.gz\"",
            Assert.Single(response.Headers.GetValues("Content-Disposition")));
        response.Body.Position = 0;
        using var gzip = new System.IO.Compression.GZipStream(response.Body, System.IO.Compression.CompressionMode.Decompress);
        using var doc = await JsonDocument.ParseAsync(gzip);
        Assert.Equal(SessionExportDocument.FormatName, doc.RootElement.GetProperty("format").GetString());
        Assert.Equal((HomeTenant, Session), (doc.RootElement.GetProperty("tenantId").GetString(), doc.RootElement.GetProperty("sessionId").GetString()));
    }

    // ---------------------------------------------------------------- fixture

    private static RequestContext GlobalAdmin() => new()
    {
        TenantId = HomeTenant,
        TargetTenantId = HomeTenant,
        UserPrincipalName = GaUpn,
        IsGlobalAdmin = true,
        UserRole = Constants.GlobalRoles.GlobalAdmin,
    };

    private static TableEntity SessionRow(string status) => new(HomeTenant, Session)
    {
        ["Status"] = status,
        ["DeletionState"] = SessionDeletionState.None,
    };

    /// <summary>A reader that holds the session row in <paramref name="tenant"/> only.</summary>
    private static Mock<ISessionDeletionInventoryReader> Reader(string tenant, TableEntity row)
    {
        var reader = new Mock<ISessionDeletionInventoryReader>(MockBehavior.Strict);
        reader.Setup(r => r.GetSessionRowAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string t, string s, CancellationToken _) => t == tenant && s == Session ? row : null);
        return reader;
    }

    private static Mock<IMaintenanceRepository> Audit(bool recorded)
    {
        var audit = new Mock<IMaintenanceRepository>(MockBehavior.Strict);
        audit.Setup(a => a.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
            .ReturnsAsync(recorded);
        return audit;
    }

    private static Task<HttpResponseData> RunTicket(
        Mock<ISessionDeletionInventoryReader> reader, Mock<IMaintenanceRepository> audit, RequestContext caller, string sessionId)
    {
        var (req, context) = EndpointHarness.Request(caller.TenantId, requestContext: caller,
            path: $"/api/global/sessions/{sessionId}/export-ticket");
        return new SessionExportTicketFunction(NullLogger<SessionExportTicketFunction>.Instance, reader.Object, audit.Object)
            .Run(req, sessionId, context);
    }

    private static string ExportTicket() => DiagnosticsDownloadTicket.Encode(
        HomeTenant, Session, SessionExportTicketFunction.DestinationLabel, purpose: DiagnosticsDownloadTicket.SessionExportPurpose);

    /// <summary>A manifest builder whose session has <paramref name="sessionRow"/> as its Sessions row (none: deleted).</summary>
    private static Mock<DeletionManifestBuilder> Builder(TableEntity? sessionRow)
    {
        var final = new DeletionStep { Order = 18, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final };
        if (sessionRow != null)
        {
            var dump = TableEntityDumpConverter.MapEntityToDump(sessionRow);
            dump.Table = Constants.TableNames.Sessions;
            final.Rows.Add(dump);
            final.RowCount = 1;
        }
        var builder = new Mock<DeletionManifestBuilder>(MockBehavior.Strict, Mock.Of<ISessionDeletionInventoryReader>());
        builder.Setup(b => b.BuildAsync(HomeTenant, Session, It.IsAny<string>(), It.IsAny<DeletionActor>(),
                It.IsAny<DeletionRetentionContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync(new DeletionManifest { TenantId = HomeTenant, SessionId = Session, Steps = { final } });
        return builder;
    }

    private static Task<HttpResponseData> RunDownload(Mock<DeletionManifestBuilder> builder, string ticket)
    {
        var (req, context) = EndpointHarness.Request(HomeTenant, queryString: "?t=" + Uri.EscapeDataString(ticket),
            path: "/api/global/session-exports/download");
        var export = new SessionExportService(builder.Object, Mock.Of<ISessionCopyStore>(), Mock.Of<IConfigRepository>());
        var rateLimit = new RateLimitService(new MemoryCache(new MemoryCacheOptions()), NullLogger<RateLimitService>.Instance);
        return new SessionExportDownloadFunction(NullLogger<SessionExportDownloadFunction>.Instance, export, rateLimit)
            .Run(req, context);
    }
}
