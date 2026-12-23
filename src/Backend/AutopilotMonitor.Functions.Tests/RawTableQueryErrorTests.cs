using System.Net;
using System.Text;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using RequestContext = AutopilotMonitor.Functions.Helpers.RequestContext;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// GET /api/global/raw/tables/{tableName}: a filter the store refuses is the caller's to fix and must not read as a
/// server fault worth a retry. Table Storage answers 400 for a filter it cannot parse and 501 for one it parses but
/// does not support; <c>Status eq Failed</c> is the second kind, it compares two columns.
/// </summary>
public class RawTableQueryErrorTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";

    [Theory]
    [InlineData(400, HttpStatusCode.BadRequest, "column names exist")]
    [InlineData(501, HttpStatusCode.BadRequest, "single quotes")]
    [InlineData(503, HttpStatusCode.InternalServerError, null)]
    public async Task A_refused_filter_is_a_bad_request_and_an_outage_is_not(int storeStatus, HttpStatusCode expected, string? hint)
    {
        var table = new Mock<TableClient>();
        table.Setup(c => c.QueryAsync<TableEntity>(
                It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Throws(new RequestFailedException(storeStatus, "The store said no."));
        var service = new Mock<TableServiceClient>();
        service.Setup(c => c.GetTableClient(It.IsAny<string>())).Returns(table.Object);
        var admin = new RequestContext { TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true };
        var (req, context) = EndpointHarness.Request(Tenant, queryString: "?filter=Status%20eq%20Failed", requestContext: admin);
        var sut = new TableQueryFunction(
            NullLogger<TableQueryFunction>.Instance,
            new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance),
            new DetectionOptOutService(() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>())));

        var response = await sut.QueryTable(req, Constants.TableNames.SessionsIndex, context);

        Assert.Equal(expected, response.StatusCode);
        response.Body.Position = 0;
        var body = await new StreamReader(response.Body, Encoding.UTF8).ReadToEndAsync();
        if (hint != null) Assert.Contains(hint, body);
        else Assert.DoesNotContain("single quotes", body);
    }

    [Fact]
    public async Task An_unknown_table_name_points_to_the_table_list()
    {
        var admin = new RequestContext { TenantId = Tenant, TargetTenantId = Tenant, UserPrincipalName = "ga@contoso.com", IsGlobalAdmin = true };
        var (req, context) = EndpointHarness.Request(Tenant, requestContext: admin);
        var sut = new TableQueryFunction(
            NullLogger<TableQueryFunction>.Instance,
            new TableStorageService(new Mock<TableServiceClient>().Object, NullLogger<TableStorageService>.Instance),
            new DetectionOptOutService(() => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>())));

        var response = await sut.QueryTable(req, "Session", context);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        response.Body.Position = 0;
        Assert.Contains("lists the tables", await new StreamReader(response.Body, Encoding.UTF8).ReadToEndAsync());
    }
}
