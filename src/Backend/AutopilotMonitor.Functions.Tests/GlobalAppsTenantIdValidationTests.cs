using System.Web;
using AutopilotMonitor.Functions.Functions.Apps;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Unit tests for the shared <c>?tenantId=</c> query-param validator used by
/// the three <c>global/apps/*</c> Global-Admin endpoints
/// (<see cref="GetGlobalAppsListFunction"/>, <see cref="GetGlobalAppAnalyticsFunction"/>,
/// <see cref="GetGlobalAppSessionsFunction"/>).
///
/// A malformed tenantId previously reached the table-storage query layer as a
/// raw string; this test ensures the guard short-circuits with a predictable
/// false (→ 400 BadRequest in the caller) for anything that isn't a GUID.
/// </summary>
public class GlobalAppsTenantIdValidationTests
{
    [Theory]
    [InlineData(null)]                                       // not supplied → aggregate all tenants
    [InlineData("")]                                         // empty string → same
    [InlineData("00000000-0000-0000-0000-000000000000")]     // empty GUID is still valid-format
    [InlineData("11111111-2222-3333-4444-555555555555")]     // normal GUID
    [InlineData("{11111111-2222-3333-4444-555555555555}")]   // braced GUID (Guid.TryParse accepts)
    public void Accepts_NullEmpty_And_ValidGuids(string? raw)
    {
        Assert.True(AppsAnalyticsHelper.IsValidOptionalTenantIdQueryParam(raw));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("notaguid")]
    [InlineData("11111111-2222-3333-4444")]                  // truncated
    [InlineData("11111111-2222-3333-4444-5555555555555")]    // too long
    [InlineData("'; DROP TABLE devices; --")]                // injection attempt
    [InlineData("../admin")]
    public void Rejects_MalformedValues(string raw)
    {
        Assert.False(AppsAnalyticsHelper.IsValidOptionalTenantIdQueryParam(raw));
    }

    [Theory]
    [InlineData("", true, "appName is required")]
    [InlineData("appName=%20", true, "appName is required")]
    [InlineData("appName=X&tenantId=nope", true, "tenantId must be a valid GUID")]
    [InlineData("appName=X&source=choco", true, "source must be one of: ime, realmjoin")]
    // A tenant route takes its tenant from the caller: a tenantId in the query is neither read nor judged.
    [InlineData("appName=X&tenantId=nope", false, "")]
    public void AppQuery_NamesTheFirstWrongArgument(string query, bool readTenantId, string message)
    {
        Assert.Equal(message.Length == 0, AppsAnalyticsHelper.TryParseAppQuery(HttpUtility.ParseQueryString(query), readTenantId, out _, out var error));
        Assert.Equal(message, error);
    }

    [Fact]
    public void AppQuery_ReadsTheTenantOnlyOnTheGlobalRoutes()
    {
        const string tenant = "a1b2c3d4-e5f6-4890-abcd-ef1234567890";
        var query = HttpUtility.ParseQueryString($"appName=Contoso+VPN&days=7&source=RealmJoin&tenantId={tenant}");

        Assert.True(AppsAnalyticsHelper.TryParseAppQuery(query, readTenantId: true, out var global, out _));
        Assert.True(AppsAnalyticsHelper.TryParseAppQuery(query, readTenantId: false, out var own, out _));

        Assert.Equal(new AppsAnalyticsHelper.AppQuery("Contoso VPN", tenant, 7, "realmjoin"), global);
        Assert.Equal(global with { TenantId = null }, own);
    }
}
