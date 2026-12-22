using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Vulnerability;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using Azure;
using Azure.Data.Tables;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The rows of the CVE and event session searches: a sessions-by-cve row carries the CVE's exposure
/// on its session (the <c>cve</c> key) exactly as the CveIndex writer stored it, and both routes take
/// the <c>fields=</c> projection of search/sessions, kept by their nextLink.
/// </summary>
public class SessionSearchRowsTests
{
    private const string Tenant = "11111111-1111-4111-8111-111111111111";
    private const string SessionA = "22222222-2222-4222-8222-222222222222";
    private const string SessionB = "33333333-3333-4333-8333-333333333333";
    private const string SessionDeleted = "44444444-4444-4444-8444-444444444444";
    private const string Cve = "CVE-2025-0411";

    private static readonly JsonSerializerOptions Wire = ApiJsonOptions.Create();

    private static Dictionary<string, object> Vuln(double cvss, bool kev, double? epss)
    {
        var vuln = new Dictionary<string, object>
        {
            ["cveId"] = Cve,
            ["cvssScore"] = cvss,
            ["cvssSeverity"] = NvdFixture.Severity(cvss),
            ["isKev"] = kev,
            ["priority"] = CvePriority.Compute(kev, epss, cvss),
        };
        if (epss.HasValue) vuln["epssScore"] = epss.Value;
        return vuln;
    }

    /// <summary>The finding the correlation writes for one installed program, as the report stores it.</summary>
    private static Dictionary<string, object> Finding(string software, string version, Dictionary<string, object> vuln)
        => VulnerabilityCorrelationService.BuildFinding(software, version, "cpe:2.3:a:7-zip:7-zip", "exact", false,
            new List<Dictionary<string, object>> { vuln });

    /// <summary>The CveIndex row the writer stores for that finding.</summary>
    private static TableEntity IndexRow(string sessionId, Dictionary<string, object> finding)
        => Assert.Single(TableStorageService.BuildCveIndexEntities(Tenant, sessionId, new List<Dictionary<string, object>> { finding }));

    private static SessionSummary Session(string sessionId, string deviceName) => new()
    {
        SessionId = sessionId,
        TenantId = Tenant,
        DeviceName = deviceName,
        SerialNumber = "SN-" + deviceName,
        Status = SessionStatus.Succeeded,
        StartedAt = new DateTime(2026, 12, 14, 14, 14, 0, DateTimeKind.Utc),
        ConnectionType = "WiFi",
    };

    // -----------------------------------------------------------------------
    // The cve key is what the writer stored
    // -----------------------------------------------------------------------

    [Fact]
    public void Exposure_CarriesEveryValueTheWriterStored()
    {
        var finding = Finding("7-Zip 23.01 (x64 edition)", "23.01.00.0", Vuln(7.0, kev: true, epss: 0.46));
        var vuln = Assert.Single((List<Dictionary<string, object>>)finding["vulnerabilities"]);

        var exposure = TableStorageService.ToCveSessionExposure(IndexRow(SessionA, finding));

        Assert.Equal("7-Zip 23.01 (x64 edition)", exposure.SoftwareName);
        Assert.Equal("7-zip:7-zip", exposure.Product);
        Assert.Equal(7.0, exposure.CvssScore);
        Assert.Equal(vuln["cvssSeverity"], exposure.CvssSeverity);
        Assert.True(exposure.IsKev);
        Assert.Equal(0.46, exposure.EpssScore);
        Assert.Equal(vuln["priority"], exposure.Priority);
        Assert.Equal(finding["riskLevel"], exposure.OverallRisk);
        Assert.NotNull(exposure.DetectedAt);
    }

    [Fact]
    public void Exposure_LeavesOutWhatAnIndexRowLacks()
    {
        // An unscored CVE: the writer stores no EpssScore column.
        var unscored = TableStorageService.ToCveSessionExposure(
            IndexRow(SessionA, Finding("7-Zip 22.01", "22.01", Vuln(7.0, kev: false, epss: null))));
        Assert.Null(unscored.EpssScore);

        // A row written before Product, Priority and EpssScore existed.
        var legacy = new TableEntity($"{Tenant}_{Cve}", SessionA)
        {
            ["SessionId"] = SessionA, ["TenantId"] = Tenant, ["CveId"] = Cve, ["SoftwareName"] = "7-Zip 22.01",
            ["Product"] = "", ["CvssScore"] = 7.0, ["CvssSeverity"] = "HIGH", ["IsKev"] = false, ["OverallRisk"] = "high",
        };
        var json = JsonSerializer.SerializeToElement(TableStorageService.ToCveSessionExposure(legacy), Wire);

        Assert.Equal(
            new[] { "softwareName", "cvssScore", "cvssSeverity", "isKev", "overallRisk" },
            json.EnumerateObject().Select(p => p.Name));
    }

    // -----------------------------------------------------------------------
    // The page joins each session with its own index row
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Page_JoinsEachSessionWithItsOwnIndexRow_AndDropsASessionDeletedSinceIndexing()
    {
        var rows = new List<TableEntity>
        {
            IndexRow(SessionA, Finding("7-Zip 23.01 (x64 edition)", "23.01.00.0", Vuln(7.0, kev: true, epss: 0.46))),
            IndexRow(SessionDeleted, Finding("7-Zip 24.08", "24.08", Vuln(7.0, kev: true, epss: 0.30))),
            IndexRow(SessionB, Finding("7-Zip 22.01", "22.01", Vuln(7.0, kev: false, epss: null))),
        };
        var index = new Mock<TableClient>();
        index.Setup(t => t.QueryAsync<TableEntity>(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncPageable<TableEntity>.FromPages(new[] { Page<TableEntity>.FromValues(rows, null, Mock.Of<Response>()) }));
        var sessions = new Mock<TableClient>();
        sessions.Setup(t => t.GetEntityAsync<TableEntity>(Tenant, It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string partitionKey, string rowKey, IEnumerable<string> _, CancellationToken _) => rowKey == SessionDeleted
                ? Task.FromException<Response<TableEntity>>(new RequestFailedException(404, "gone"))
                : Task.FromResult(Response.FromValue(
                    new TableEntity(partitionKey, rowKey) { ["Status"] = "Succeeded", ["DeviceName"] = "DEV-" + rowKey[..4] },
                    Mock.Of<Response>())));
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.CveIndex)).Returns(index.Object);
        service.Setup(s => s.GetTableClient(Constants.TableNames.Sessions)).Returns(sessions.Object);
        var storage = new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance);

        var page = await storage.SearchSessionsByCvePageAsync(Tenant, Cve, null, null, startedAfter: null, startedBefore: null, pageSize: 10, continuation: null, hiddenTenantIds: Array.Empty<string>());

        Assert.Equal(new[] { SessionA, SessionB }, page.Items.Select(h => h.Session.SessionId));
        Assert.Equal(new[] { "7-Zip 23.01 (x64 edition)", "7-Zip 22.01" }, page.Items.Select(h => h.Exposure.SoftwareName));
        Assert.Equal(new double?[] { 0.46, null }, page.Items.Select(h => h.Exposure.EpssScore));
    }

    // -----------------------------------------------------------------------
    // Row shapes on the wire
    // -----------------------------------------------------------------------

    private static CveSessionHit Hit(string sessionId, string deviceName) => new(
        Session(sessionId, deviceName),
        TableStorageService.ToCveSessionExposure(IndexRow(sessionId, Finding("7-Zip 23.01 (x64 edition)", "23.01.00.0", Vuln(7.0, kev: true, epss: 0.46)))));

    private static JsonElement Rows(IReadOnlyList<CveSessionHit> hits, string? fields)
        => JsonSerializer.SerializeToElement(
            new CveSessionListResponse { Success = true, Count = hits.Count, Sessions = SearchSessionsByCveFunction.BuildRows(hits, fields) },
            Wire).GetProperty("sessions");

    [Fact]
    public void Rows_WithoutFields_AreTheFullSessionWithCveAppended()
    {
        var hit = Hit(SessionA, "DESKTOP-TEST01");

        var row = Assert.Single(Rows(new[] { hit }, null).EnumerateArray().ToList());

        var session = JsonSerializer.SerializeToElement(hit.Session, Wire).EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(session.Append("cve"), row.EnumerateObject().Select(p => p.Name));
        Assert.Equal(
            JsonSerializer.SerializeToElement(hit.Exposure, Wire).GetRawText(),
            row.GetProperty("cve").GetRawText());
    }

    [Theory]
    [InlineData("sessionId,deviceName", new[] { "sessionId", "deviceName" })]
    [InlineData("deviceName,cve,connectionType", new[] { "deviceName", "connectionType", "cve" })]
    [InlineData("cve", new[] { "cve" })]
    [InlineData("CVE,SessionId", new[] { "sessionId", "cve" })]
    public void Rows_WithFields_AreTheProjection_WithCveOnlyWhenNamed(string fields, string[] keys)
    {
        var row = Assert.Single(Rows(new[] { Hit(SessionA, "DESKTOP-TEST01") }, fields).EnumerateArray().ToList());

        Assert.Equal(keys, row.EnumerateObject().Select(p => p.Name));
        if (keys.Contains("cve")) Assert.Equal("7-Zip 23.01 (x64 edition)", row.GetProperty("cve").GetProperty("softwareName").GetString());
    }

    // -----------------------------------------------------------------------
    // Both routes end to end: projection and the nextLink that keeps it
    // -----------------------------------------------------------------------

    private static readonly AutopilotMonitor.Functions.Helpers.RequestContext GlobalAdmin = new()
    {
        TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true, UserRole = "GlobalAdmin",
    };

    private static HttpRequestData Req(string query)
        => EndpointHarness.Request(Tenant, queryString: "?" + query, requestContext: GlobalAdmin).Req;

    private static JsonElement Body(HttpResponseData response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var doc = JsonDocument.Parse(response.Body);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task ByEvent_ProjectsFields_AndItsNextLinkKeepsThem()
    {
        var repo = new Mock<ISessionRepository>();
        repo.Setup(r => r.SearchSessionsByEventPageAsync(It.IsAny<string?>(), "script_failed", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(new RawPage<SessionSummary>(new[] { Session(SessionA, "DESKTOP-TEST02") }, "next-page"));
        var function = new SearchSessionsByEventFunction(NullLogger<SearchSessionsByEventFunction>.Instance, repo.Object, OptOutDoubles.None(), TelemetryDoubles.None());

        var body = Body(await function.RunGlobal(Req("eventType=script_failed&fields=sessionId,deviceName,connectionType")));

        var row = Assert.Single(body.GetProperty("sessions").EnumerateArray().ToList());
        Assert.Equal(new[] { "sessionId", "deviceName", "connectionType" }, row.EnumerateObject().Select(p => p.Name));
        Assert.Contains("fields=sessionId%2CdeviceName%2CconnectionType", body.GetProperty("nextLink").GetString());
    }

    [Fact]
    public async Task ByEvent_WithoutFields_StaysTheFullSession()
    {
        var repo = new Mock<ISessionRepository>();
        repo.Setup(r => r.SearchSessionsByEventPageAsync(It.IsAny<string?>(), "script_failed", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(new RawPage<SessionSummary>(new[] { Session(SessionA, "DESKTOP-TEST02") }, null));
        var function = new SearchSessionsByEventFunction(NullLogger<SearchSessionsByEventFunction>.Instance, repo.Object, OptOutDoubles.None(), TelemetryDoubles.None());

        var body = Body(await function.RunGlobal(Req("eventType=script_failed")));

        var row = Assert.Single(body.GetProperty("sessions").EnumerateArray().ToList());
        Assert.Equal(
            JsonSerializer.SerializeToElement(Session(SessionA, "DESKTOP-TEST02"), Wire).GetRawText(),
            row.GetRawText());
    }

    [Fact]
    public async Task ByCve_ProjectsFieldsWithCve_AndItsNextLinkKeepsThem()
    {
        var repo = new Mock<ISessionRepository>();
        repo.Setup(r => r.SearchSessionsByCvePageAsync(It.IsAny<string?>(), Cve, It.IsAny<double?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>>()))
            .ReturnsAsync(new RawPage<CveSessionHit>(new[] { Hit(SessionA, "DESKTOP-TEST01") }, "next-page"));
        var function = new SearchSessionsByCveFunction(NullLogger<SearchSessionsByCveFunction>.Instance, repo.Object, OptOutDoubles.None(), TelemetryDoubles.None());

        var body = Body(await function.RunGlobal(Req($"cveId={Cve}&fields=deviceName,connectionType,cve")));

        var row = Assert.Single(body.GetProperty("sessions").EnumerateArray().ToList());
        Assert.Equal(new[] { "deviceName", "connectionType", "cve" }, row.EnumerateObject().Select(p => p.Name));
        Assert.Equal(7.0, row.GetProperty("cve").GetProperty("cvssScore").GetDouble());
        Assert.Contains("fields=deviceName%2CconnectionType%2Ccve", body.GetProperty("nextLink").GetString());
    }
}
