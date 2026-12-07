using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The PlatformRoleChanged ops event (D-461), the only trail of platform role changes. Its message names the tenant the
/// role resolves under: the operator typed a name, and the tenant is what decides which account that name means.
/// </summary>
public class PlatformRoleChangedEventTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Operator = "ga@operator.example";
    private const string Upn = "new.admin@vendor.example";

    [Theory]
    [InlineData(null, Constants.GlobalRoles.GlobalAdmin, Tenant,
        "Platform role granted: " + Upn + " is now GlobalAdmin, bound to tenant " + Tenant + " (by " + Operator + ")")]
    [InlineData(Constants.GlobalRoles.GlobalReader, Constants.GlobalRoles.GlobalAdmin, Tenant,
        "Platform role changed: " + Upn + " GlobalReader -> GlobalAdmin, bound to tenant " + Tenant + " (by " + Operator + ")")]
    [InlineData(Constants.GlobalRoles.GlobalAdmin, null, Tenant,
        "Platform role removed: " + Upn + " was GlobalAdmin, bound to tenant " + Tenant + " (by " + Operator + ")")]
    [InlineData(Constants.GlobalRoles.GlobalAdmin, null, null,
        "Platform role removed: " + Upn + " was GlobalAdmin, without an identity binding (by " + Operator + ")")]
    public async Task The_message_names_the_tenant_the_role_resolves_under(string? previousRole, string? role, string? homeTenantId,
        string expected)
    {
        var events = new List<OpsEventEntry>();

        await TestNotifications.CapturingOpsEvents(events)
            .RecordPlatformRoleChangedAsync(new PlatformRoleChange(Upn, previousRole, role, homeTenantId), Operator);

        var entry = Assert.Single(events);
        Assert.Equal(expected, entry.Message);
        Assert.Equal(OpsEventTypes.PlatformRoleChanged, entry.EventType);
        Assert.Equal(OpsEventSeverity.Warning, entry.Severity);
        Assert.Equal(homeTenantId, entry.TenantId);
        Assert.Equal(Operator, entry.UserId);
    }
}
