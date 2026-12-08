using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// McpAccessPolicy.AllMembers means "every effective MEMBER of the token's tenant", never "every
/// authenticated token": an employee who signs in without a role (Progress Portal end-user) or a token from
/// an organization that never onboarded is denied. Membership is decided by the shared
/// <see cref="TenantMemberRoleResolver"/> (table first, Entra app-role claim when the tenant opted in), the
/// explicit grants (platform role, delegated scope, enabled McpUsers row) keep working, and the McpUsers
/// table doubles as the per-user override list (usage plan, block). A denied account is told what to do:
/// ask a Tenant Admin when its organization has a tenant, set the organization up when it has none.
/// </summary>
public class McpUserServiceAllMembersTests
{
    private const string Upn = "operator@customer.example";
    private const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    private const string ManagedTenant = "22222222-2222-2222-2222-222222222222";
    private const string Oid = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";

    private readonly Mock<IAdminRepository> _adminRepo = new();
    private readonly Mock<IConfigRepository> _configRepo = new();
    private readonly Mock<GlobalAdminService> _globalAdmin;
    private readonly Mock<DelegatedAdminService> _delegatedAdmin;
    private readonly StubTenantMemberRoleResolver _memberRoles = new();
    private readonly McpUserService _sut;

    public McpUserServiceAllMembersTests()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var bindings = new StubAdminIdentityBindingService(bound: true);
        _globalAdmin = new Mock<GlobalAdminService>(
            _adminRepo.Object, bindings, cache, NullLogger<GlobalAdminService>.Instance) { CallBase = false };
        _globalAdmin.Setup(x => x.GetGlobalRoleAsync(It.IsAny<AdminIdentity?>())).ReturnsAsync((string?)null);
        _delegatedAdmin = new Mock<DelegatedAdminService>(
            _adminRepo.Object, bindings, new StubTenantEntitlementService(TenantEdition.Pro),
            cache, NullLogger<DelegatedAdminService>.Instance) { CallBase = false };
        _delegatedAdmin.Setup(x => x.GetScopeAsync(It.IsAny<AdminIdentity?>())).ReturnsAsync(DelegatedScope.Empty);
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, cache) { CallBase = false };
        adminConfig.Setup(x => x.GetConfigurationAsync())
            .ReturnsAsync(new AdminConfiguration { McpAccessPolicy = McpAccessPolicy.AllMembers.ToString() });
        _adminRepo.Setup(x => x.GetMcpUserAsync(It.IsAny<string>())).ReturnsAsync((McpUserEntry?)null);
        // The home tenant is an organization that uses Autopilot Monitor unless a test takes its row away.
        _configRepo.Setup(r => r.GetTenantConfigurationAsync(It.IsAny<string>())).ReturnsAsync((TenantConfiguration?)null);
        _configRepo.Setup(r => r.GetTenantConfigurationAsync(HomeTenant))
            .ReturnsAsync(new TenantConfiguration { TenantId = HomeTenant });

        _sut = new McpUserService(
            _adminRepo.Object, bindings, cache, NullLogger<McpUserService>.Instance,
            _globalAdmin.Object, _delegatedAdmin.Object, adminConfig.Object, _memberRoles,
            new TenantConfigurationService(_configRepo.Object, NullLogger<TenantConfigurationService>.Instance, cache));
    }

    private void HomeTenantHasNoRow() =>
        _configRepo.Setup(r => r.GetTenantConfigurationAsync(HomeTenant)).ReturnsAsync((TenantConfiguration?)null);

    private void MemberOf(string tenantId, string role) =>
        _memberRoles.Verdict = (tid, upn, _) =>
            string.Equals(tid, tenantId, StringComparison.OrdinalIgnoreCase) && upn == Upn
                ? new MemberRoleInfo { Role = role }
                : null;

    // ── who is a member ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Constants.TenantRoles.Admin)]
    [InlineData(Constants.TenantRoles.Operator)]
    [InlineData(Constants.TenantRoles.Viewer)]
    public async Task EffectiveTenantRole_IsAllowed_AsAllMembers(string role)
    {
        MemberOf(HomeTenant, role);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.True(result.IsAllowed);
        Assert.Equal("AllMembers", result.AccessGrant);
        Assert.False(result.IsGlobalAdmin);
        Assert.Null(result.GlobalRole);
        Assert.Equal(role, result.TenantRole);
    }

    [Fact]
    public async Task ClientCappedMember_ReportsViewer()
    {
        // The application cap applies to the reported role exactly as to every tenant endpoint, so a person
        // reached through an admitted foreign client is never offered the Admin-only dry-run tools.
        MemberOf(HomeTenant, Constants.TenantRoles.Admin);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid, clientCapped: true));

        Assert.True(result.IsAllowed);
        Assert.Equal(Constants.TenantRoles.Viewer, result.TenantRole);
    }

    [Fact]
    public async Task ATokenWithoutACompleteIdentity_IsDenied()
    {
        var result = await _sut.IsAllowedAsync(null);

        Assert.False(result.IsAllowed);
        Assert.Equal(Constants.McpAccessDenials.MissingIdentity, result.DenialCode);
    }

    [Fact]
    public async Task AuthenticatedWithoutRole_IsDenied()
    {
        // The Progress Portal end-user: a valid token from an onboarded tenant, no TenantAdmins row, no claim.
        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.Contains("no role in its organization's tenant", result.Reason);
        Assert.Equal(Constants.McpAccessDenials.NoTenantRole, result.DenialCode);
        Assert.Equal(new[] { (HomeTenant, Upn) }, _memberRoles.Lookups);
    }

    [Fact]
    public async Task AnAccountOfAnOrganizationWithoutATenant_IsToldToSetItUp()
    {
        // No tenant row: there is no Tenant Admin who could add the account, so the reason names the way in.
        HomeTenantHasNoRow();

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.Equal(
            "User not enabled for MCP usage (your organization is not set up in Autopilot Monitor yet — get started at https://www.autopilotmonitor.com)",
            result.Reason);
        Assert.Equal(Constants.McpAccessDenials.OrganizationNotSetUp, result.DenialCode);
    }

    [Fact]
    public async Task AFailedTenantRead_IsNeverReportedAsAnOrganizationWithoutATenant()
    {
        // "Could not read" is not "no tenant": the check fails instead of sending the account to set up an
        // organization that may well be set up. The MCP server reports a failed check as unavailable.
        _configRepo.Setup(r => r.GetTenantConfigurationAsync(HomeTenant))
            .ThrowsAsync(new RequestFailedException(503, "Server busy"));

        await Assert.ThrowsAsync<RequestFailedException>(
            () => _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid)));
    }

    [Fact]
    public async Task AMemberEntryOfAPreviousAccount_IsDenied_WithThatReason()
    {
        // D-456: a re-created account (or a reassigned UPN) is told to be added again, not that it has no role.
        _memberRoles.BoundToOtherAccount = true;

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.Equal(McpUserService.MemberEntryOfPreviousAccountMessage, result.Reason);
        Assert.Equal(Constants.McpAccessDenials.MemberEntryOfPreviousAccount, result.DenialCode);
    }

    [Fact]
    public async Task TheMembershipIsResolvedForTheCallersIdentity()
    {
        MemberOf(HomeTenant, Constants.TenantRoles.Viewer);

        await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        var caller = Assert.Single(_memberRoles.Callers);
        Assert.Equal((Upn.ToLowerInvariant(), HomeTenant, Oid), (caller!.Upn, caller.TenantId, caller.ObjectId));
    }

    [Fact]
    public async Task MembershipIsResolvedInTheTokenTenant_NotElsewhere()
    {
        // A role in some OTHER tenant is not a role in the tenant the token was issued for.
        MemberOf(ManagedTenant, Constants.TenantRoles.Admin);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
    }

    [Fact]
    public async Task MissingTenantId_IsDenied_WithoutResolvingMembership()
    {
        _memberRoles.Verdict = (_, _, _) => new MemberRoleInfo { Role = Constants.TenantRoles.Admin };

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, null, Oid));

        Assert.False(result.IsAllowed);
        Assert.Empty(_memberRoles.Lookups);
    }

    [Fact]
    public async Task AppRoles_ReachTheResolver()
    {
        // Claim-derived membership is the resolver's job (gated by the tenant's opt-in); the service must
        // hand the token's roles through unchanged.
        IReadOnlyList<string>? seen = null;
        _memberRoles.Verdict = (_, _, roles) =>
        {
            seen = roles;
            return roles != null && roles.Contains(Constants.TenantRoles.Operator)
                ? new MemberRoleInfo { Role = Constants.TenantRoles.Operator }
                : null;
        };

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid), new[] { Constants.TenantRoles.Operator });

        Assert.True(result.IsAllowed);
        Assert.Equal(new[] { Constants.TenantRoles.Operator }, seen);
    }

    // ── explicit grants still hold, in the same order as WhitelistOnly ──────────

    [Fact]
    public async Task PlatformRole_WinsOverMembership_AndReportsItsGrant()
    {
        _globalAdmin.Setup(x => x.GetGlobalRoleAsync(It.IsAny<AdminIdentity?>()))
            .ReturnsAsync(Constants.GlobalRoles.GlobalAdmin);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.True(result.IsAllowed);
        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, result.AccessGrant);
        Assert.True(result.IsGlobalAdmin);
        Assert.Null(result.TenantRole);
        Assert.Empty(_memberRoles.Lookups);
    }

    [Fact]
    public async Task DelegatedAdmin_WithoutHomeMembership_IsAllowed()
    {
        // An MSP whose own home tenant is not a customer: no home role, but a curated delegated scope. The
        // home role is looked up only to report it — it grants nothing here.
        HomeTenantHasNoRow();
        _delegatedAdmin.Setup(x => x.GetScopeAsync(It.IsAny<AdminIdentity?>()))
            .ReturnsAsync(new DelegatedScope(new Dictionary<string, string>
            {
                [ManagedTenant] = Constants.DelegatedRoles.DelegatedReader,
            }));

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.True(result.IsAllowed);
        Assert.Equal("DelegatedAdmin", result.AccessGrant);
        Assert.Equal(new[] { ManagedTenant }, result.DelegatedTenantIds);
        Assert.Null(result.TenantRole);
        Assert.Equal(new[] { (HomeTenant, Upn) }, _memberRoles.Lookups);
    }

    [Fact]
    public async Task EnabledMcpUsersRow_GrantsANonMember()
    {
        _adminRepo.Setup(x => x.GetMcpUserAsync(Upn))
            .ReturnsAsync(new McpUserEntry { Upn = Upn, IsEnabled = true, UsagePlan = "pro" });

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.True(result.IsAllowed);
        Assert.Equal("McpUser", result.AccessGrant);
        Assert.Null(result.TenantRole);
    }

    [Fact]
    public async Task EnabledMcpUsersRow_ReportsTheHomeRole()
    {
        MemberOf(HomeTenant, Constants.TenantRoles.Admin);
        _adminRepo.Setup(x => x.GetMcpUserAsync(Upn))
            .ReturnsAsync(new McpUserEntry { Upn = Upn, IsEnabled = true });

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.True(result.IsAllowed);
        Assert.Equal("McpUser", result.AccessGrant);
        Assert.Equal(Constants.TenantRoles.Admin, result.TenantRole);
    }

    [Fact]
    public async Task DisabledMcpUsersRow_BlocksAMember()
    {
        // The per-user override list's "block" lever: a tenant member the operator disabled stays out.
        MemberOf(HomeTenant, Constants.TenantRoles.Admin);
        _adminRepo.Setup(x => x.GetMcpUserAsync(Upn))
            .ReturnsAsync(new McpUserEntry { Upn = Upn, IsEnabled = false });

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.Contains("disabled on the MCP whitelist", result.Reason);
        Assert.Equal(Constants.McpAccessDenials.AccountDisabled, result.DenialCode);
    }
}
