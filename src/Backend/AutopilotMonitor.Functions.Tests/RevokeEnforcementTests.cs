using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Covers the SignalR revoke-enforcement cores of <see cref="DelegatedAdminManagementFunction"/> and
/// <see cref="TenantGroupManagementFunction"/> (extracted seams — the HTTP entry points are intentionally
/// not exercised, same rationale as <see cref="GetAllBlockedDevicesFunctionTests"/>). Locks in three
/// security invariants: (1) a miss (no assignment row) neither audits nor disconnects — a typo must not
/// write false customer-visible "access removed" rows while the real grant stays live; (2) a real
/// revoke/disable/unassign/group-delete always cuts the affected UPN's live streams (group authorization
/// is join-time only) under its bound tenant, the only one the grant resolved under; (3) grant validation is
/// fail-closed (GUID tenantId, recognized roles only).
/// </summary>
public class RevokeEnforcementTests
{
    private const string Upn = "MSP-Admin@Partner.Example";
    private const string UpnLower = "msp-admin@partner.example";
    private const string TenantA = "11111111-1111-1111-1111-111111111111";
    private const string TenantB = "22222222-2222-2222-2222-222222222222";
    private const string GroupId = "tpl-aaaaaaaa";

    /// <summary>Resolver stub: never consulted by the revoke/validation seams under test (loose mock ⇒ null).</summary>
    private static AdminIdentityResolver Resolver() =>
        new Mock<AdminIdentityResolver>(
            Mock.Of<IMetricsRepository>(),
            new Mock<TenantConfigurationService>(Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance,
                new MemoryCache(new MemoryCacheOptions())) { CallBase = false }.Object,
            NullLogger<AdminIdentityResolver>.Instance) { CallBase = false }.Object;

    private static DelegatedAdminService BuildService(Mock<IAdminRepository> repo, AdminIdentityBindingService bindings) =>
        new(
            repo.Object,
            bindings,
            new StubTenantEntitlementService(AutopilotMonitor.Functions.Security.TenantEdition.Pro),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<DelegatedAdminService>.Instance);

    /// <summary>Slot service over the same mocked repo (the revoke/validation seams never reach it).</summary>
    private static DelegatedSlotService BuildSlots(Mock<IAdminRepository> repo) =>
        new(repo.Object, Mock.Of<IConfigRepository>(), Mock.Of<IDelegationInvitationRepository>(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<DelegatedSlotService>.Instance);

    private static Mock<IMaintenanceRepository> BuildAuditRepo()
    {
        var audit = new Mock<IMaintenanceRepository>();
        audit.Setup(a => a.LogAuditEntryAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
            .ReturnsAsync(true);
        return audit;
    }

    private static void VerifyNoAudit(Mock<IMaintenanceRepository> audit) =>
        audit.Verify(a => a.LogAuditEntryAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()), Times.Never);

    /// <summary>The tenant the revoked UPNs are bound to: a platform or delegated grant resolves only under it.</summary>
    private const string HomeTenant = "66666666-6666-6666-6666-666666666666";

    /// <summary>
    /// The bindings the service and the revoker share, as in production: every UPN of these tests homed in
    /// <see cref="HomeTenant"/> when <paramref name="bound"/>, and a release deletes the binding, as it does once the
    /// revoked row was the UPN's last cross-tenant row (D-458). A cut therefore has to use the tenant read before it.
    /// </summary>
    private static StubAdminIdentityBindingService HomedBindings(bool bound)
    {
        var bindings = new StubAdminIdentityBindingService { ReleaseDeletesBinding = true };
        if (bound)
        {
            foreach (var upn in new[] { UpnLower, "one@partner.example", "two@partner.example" })
                bindings.BoundTenants[upn] = HomeTenant;
        }
        return bindings;
    }

    private static LiveStreamRevoker Streams(FakeSignalRNotificationService signalR, AdminIdentityBindingService bindings)
        => new(signalR, bindings, NullLogger<LiveStreamRevoker>.Instance);

    private static (DelegatedAdminManagementFunction Fn, Mock<IAdminRepository> Repo,
        Mock<IMaintenanceRepository> Audit, FakeSignalRNotificationService SignalR) BuildAdminFn(bool bound = true)
    {
        var repo = new Mock<IAdminRepository>();
        var audit = BuildAuditRepo();
        var signalR = new FakeSignalRNotificationService();
        var bindings = HomedBindings(bound);
        var fn = new DelegatedAdminManagementFunction(
            NullLogger<DelegatedAdminManagementFunction>.Instance, BuildService(repo, bindings), Resolver(), audit.Object,
            Streams(signalR, bindings), BuildSlots(repo));
        return (fn, repo, audit, signalR);
    }

    private static (TenantGroupManagementFunction Fn, Mock<IAdminRepository> Repo,
        Mock<IMaintenanceRepository> Audit, FakeSignalRNotificationService SignalR) BuildGroupFn(
        ProConferralService? proConferral = null, ISelfServiceAssignees? assignees = null)
    {
        var repo = new Mock<IAdminRepository>();
        // Loose-mock defaults return a null Task — every repo read the flows touch needs a concrete setup.
        repo.Setup(r => r.GetTenantGroupAsync(It.IsAny<string>())).ReturnsAsync((TenantGroup?)null);
        repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<TenantGroupAssignment>());
        repo.Setup(r => r.GetGroupAssigneesAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<TenantGroupAssignment>());
        var audit = BuildAuditRepo();
        var signalR = new FakeSignalRNotificationService();
        var bindings = HomedBindings(bound: true);
        var fn = new TenantGroupManagementFunction(
            NullLogger<TenantGroupManagementFunction>.Instance, BuildService(repo, bindings), Resolver(), audit.Object,
            Streams(signalR, bindings), BuildSlots(repo),
            proConferral ?? TestProConferral.Inert(), assignees ?? new FakeSelfServiceAssignees(signalR));
        return (fn, repo, audit, signalR);
    }

    /// <summary>A recording conferral double (CallBase off, touches no storage): the group flows only need to prove WHAT they hand it.</summary>
    private static Mock<ProConferralService> RecordingProConferral() =>
        new(Mock.Of<IAdminRepository>(),
            new TenantConfigurationService(Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions())),
            ManagedTenantProIndex.None,
            NullLogger<ProConferralService>.Instance) { CallBase = false };

    // --- Delegated grant validation (fail-closed) ---

    [Fact]
    public void ValidateGrant_NullBody_Rejected()
        => Assert.Equal("upn and tenantId are required",
            DelegatedAdminManagementFunction.ValidateGrantRequest(null, out _, out _));

    [Theory]
    [InlineData("", TenantA)]
    [InlineData("   ", TenantA)]
    [InlineData(Upn, "")]
    public void ValidateGrant_MissingFields_Rejected(string upn, string tenantId)
        => Assert.Equal("upn and tenantId are required",
            DelegatedAdminManagementFunction.ValidateGrantRequest(
                new GrantDelegatedAdminRequest { Upn = upn, TenantId = tenantId }, out _, out _));

    [Theory]
    [InlineData("contoso.com")]
    [InlineData("not-a-guid")]
    [InlineData("11111111-1111-1111-1111")]
    public void ValidateGrant_NonGuidTenantId_Rejected(string tenantId)
        => Assert.Equal("a valid tenantId (GUID) is required",
            DelegatedAdminManagementFunction.ValidateGrantRequest(
                new GrantDelegatedAdminRequest { Upn = Upn, TenantId = tenantId }, out _, out _));

    [Theory]
    [InlineData("partner.example")]
    [InlineData("11111111-1111-1111-1111")]
    public void ValidateGrant_NonGuidHomeTenant_Rejected(string homeTenantId)
    {
        // The home tenant is OPTIONAL at the API (resolved from sign-in history / UPN domain when absent),
        // but a supplied value must be a GUID — a typo must not become a binding.
        var error = DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = Upn, TenantId = TenantA, HomeTenantId = homeTenantId }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains("homeTenantId", error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ValidateGrant_AbsentHomeTenant_IsValid_ResolvedLater(string? homeTenantId)
        => Assert.Null(DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = Upn, TenantId = TenantA, HomeTenantId = homeTenantId }, out _, out _));

    [Fact]
    public void ValidateGrant_NonGuidObjectId_Rejected()
    {
        var error = DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = Upn, TenantId = TenantA, HomeTenantId = TenantB, ObjectId = "not-a-guid" }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains("objectId", error);
    }

    [Fact]
    public void ValidateGrant_UnknownRole_Rejected()
    {
        var error = DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = Upn, TenantId = TenantA, HomeTenantId = TenantB, Role = "GlobalAdmin" }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains(Constants.DelegatedRoles.DelegatedReader, error);
    }

    [Fact]
    public void ValidateGrant_EmptyRole_DefaultsToLeastPrivilegedReader()
    {
        Assert.Null(DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = Upn, TenantId = TenantA, HomeTenantId = TenantB }, out var role, out _));
        Assert.Equal(Constants.DelegatedRoles.DelegatedReader, role);
    }

    [Fact]
    public void ValidateGrant_ExplicitDelegatedAdmin_Accepted()
    {
        Assert.Null(DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest
            {
                Upn = Upn, TenantId = TenantA, HomeTenantId = TenantB,
                ObjectId = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa", Role = Constants.DelegatedRoles.DelegatedAdmin,
            },
            out var role, out _));
        Assert.Equal(Constants.DelegatedRoles.DelegatedAdmin, role);
    }

    [Fact]
    public void ValidateGrant_UpnWithAStrayWordAfterTheDomain_Rejected()
    {
        // A grant stored under such a key is bound and audited, but nobody ever signs in with it (D-461).
        var error = DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = "msp-admin@partner.example r", TenantId = TenantA }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains("space", error);
    }

    [Fact]
    public void ValidateGrant_PastedUpn_ComesBackTrimmedAndLowerCased()
    {
        Assert.Null(DelegatedAdminManagementFunction.ValidateGrantRequest(
            new GrantDelegatedAdminRequest { Upn = $"  {Upn}\t", TenantId = TenantA }, out _, out var upn));
        Assert.Equal(UpnLower, upn);
    }

    // --- Group assignment validation (operator and self-service groups alike) ---

    [Fact]
    public void ValidateAssign_UpnWithAStrayWordAfterTheDomain_Rejected()
    {
        var error = TenantGroupManagementFunction.ValidateAssignRequest(
            new AssignGroupRequest { Upn = "msp-admin@partner.example r" }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains("space", error);
    }

    [Fact]
    public void ValidateAssign_MissingUpn_Rejected()
        => Assert.Equal(UpnInput.Required,
            TenantGroupManagementFunction.ValidateAssignRequest(new AssignGroupRequest { Upn = "  " }, out _, out _));

    [Fact]
    public void ValidateAssign_UnknownRole_Rejected()
    {
        var error = TenantGroupManagementFunction.ValidateAssignRequest(
            new AssignGroupRequest { Upn = Upn, Role = "GlobalAdmin" }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains(Constants.DelegatedRoles.DelegatedReader, error);
    }

    [Fact]
    public void ValidateAssign_NonGuidHomeTenant_Rejected()
    {
        var error = TenantGroupManagementFunction.ValidateAssignRequest(
            new AssignGroupRequest { Upn = Upn, HomeTenantId = "partner.example" }, out _, out _);
        Assert.NotNull(error);
        Assert.Contains("homeTenantId", error);
    }

    [Fact]
    public void ValidateAssign_Valid_ReturnsTheStoredUpnAndTheLeastPrivilegedRole()
    {
        Assert.Null(TenantGroupManagementFunction.ValidateAssignRequest(
            new AssignGroupRequest { Upn = $" {Upn} " }, out var upn, out var role));
        Assert.Equal(UpnLower, upn);
        Assert.Equal(Constants.DelegatedRoles.DelegatedReader, role);
    }

    // --- Revoke: 404-on-missing-row vs. audit + disconnect ---

    [Fact]
    public async Task RevokeCore_MissingRow_NoAuditNoDisconnect()
    {
        var (fn, repo, audit, signalR) = BuildAdminFn();
        repo.Setup(r => r.RemoveDelegatedAdminAsync(UpnLower, TenantA)).ReturnsAsync(false);

        var removed = await fn.RevokeCoreAsync(Upn, TenantA, "ga@vendor.example");

        Assert.False(removed);
        VerifyNoAudit(audit);
        Assert.Empty(signalR.DisconnectedUsers);
    }

    [Fact]
    public async Task RevokeCore_RemovedRow_AuditsAndDisconnectsUnderTheBoundTenant()
    {
        var (fn, repo, audit, signalR) = BuildAdminFn();
        repo.Setup(r => r.RemoveDelegatedAdminAsync(UpnLower, TenantA)).ReturnsAsync(true);

        var removed = await fn.RevokeCoreAsync(Upn, TenantA, "ga@vendor.example");

        Assert.True(removed);
        // The grant resolved only under the UPN's bound tenant — never the managed tenant it pointed at. User ids
        // are lowercase, so a mixed-case route param still hits the user's connections.
        Assert.Equal(new[] { SignalRGroupHelper.UserId(HomeTenant, UpnLower) }, signalR.DisconnectedUsers);
        audit.Verify(a => a.LogAuditEntryAsync(
            TenantA, "DELETE", "DelegatedAdmin", UpnLower, "ga@vendor.example", null), Times.Once);
    }

    [Fact]
    public async Task RevokeCore_RemovedRow_WithoutBinding_AuditsButCutsNothing()
    {
        // No binding ⇒ the grant never resolved for anyone ⇒ no connection holds its groups.
        var (fn, repo, audit, signalR) = BuildAdminFn(bound: false);
        repo.Setup(r => r.RemoveDelegatedAdminAsync(UpnLower, TenantA)).ReturnsAsync(true);

        Assert.True(await fn.RevokeCoreAsync(Upn, TenantA, "ga@vendor.example"));

        Assert.Empty(signalR.DisconnectedUsers);
        audit.Verify(a => a.LogAuditEntryAsync(
            TenantA, "DELETE", "DelegatedAdmin", UpnLower, "ga@vendor.example", null), Times.Once);
    }

    // --- Disable is a revocation too; enable never disconnects ---

    [Fact]
    public async Task SetEnabledCore_MissingRow_NoAuditNoDisconnect()
    {
        var (fn, repo, audit, signalR) = BuildAdminFn();
        repo.Setup(r => r.SetDelegatedAdminEnabledAsync(UpnLower, TenantA, false)).ReturnsAsync(false);

        var ok = await fn.SetEnabledCoreAsync(Upn, TenantA, isEnabled: false, "ga@vendor.example");

        Assert.False(ok);
        VerifyNoAudit(audit);
        Assert.Empty(signalR.DisconnectedUsers);
    }

    [Fact]
    public async Task SetEnabledCore_Disable_Disconnects()
    {
        var (fn, repo, _, signalR) = BuildAdminFn();
        repo.Setup(r => r.SetDelegatedAdminEnabledAsync(UpnLower, TenantA, false)).ReturnsAsync(true);

        var ok = await fn.SetEnabledCoreAsync(Upn, TenantA, isEnabled: false, "ga@vendor.example");

        Assert.True(ok);
        Assert.Equal(new[] { SignalRGroupHelper.UserId(HomeTenant, UpnLower) }, signalR.DisconnectedUsers);
    }

    [Fact]
    public async Task SetEnabledCore_Enable_DoesNotDisconnect()
    {
        var (fn, repo, _, signalR) = BuildAdminFn();
        repo.Setup(r => r.SetDelegatedAdminEnabledAsync(UpnLower, TenantA, true)).ReturnsAsync(true);

        var ok = await fn.SetEnabledCoreAsync(Upn, TenantA, isEnabled: true, "ga@vendor.example");

        Assert.True(ok);
        Assert.Empty(signalR.DisconnectedUsers);
    }

    // --- Group unassign: 404-on-not-assigned vs. disconnect + per-tenant audit ---

    [Fact]
    public async Task UnassignCore_NotAssigned_NoAuditNoDisconnect()
    {
        var (fn, _, audit, signalR) = BuildGroupFn(); // default: no assignments for the UPN

        var unassigned = await fn.UnassignCoreAsync(GroupId, Upn, "ga@vendor.example");

        Assert.False(unassigned);
        VerifyNoAudit(audit);
        Assert.Empty(signalR.DisconnectedUsers);
    }

    [Fact]
    public async Task UnassignCore_Assigned_DisconnectsAndAuditsPerGroupTenant()
    {
        var (fn, repo, audit, signalR) = BuildGroupFn();
        repo.Setup(r => r.GetTenantGroupAsync(GroupId)).ReturnsAsync(new TenantGroup
        {
            GroupId = GroupId,
            Name = "MSP Customers",
            TenantIds = new List<string> { TenantA, TenantB },
            AssigneeCount = 1,
        });
        repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(UpnLower))
            .ReturnsAsync(new List<TenantGroupAssignment> { new() { Upn = UpnLower, GroupId = GroupId } });
        repo.Setup(r => r.UnassignGroupAsync(UpnLower, GroupId)).ReturnsAsync(true);

        var unassigned = await fn.UnassignCoreAsync(GroupId, Upn, "ga@vendor.example");

        Assert.True(unassigned);
        Assert.Equal(new[] { SignalRGroupHelper.UserId(HomeTenant, UpnLower) }, signalR.DisconnectedUsers);
        // Lost access is audited under EACH of the group's tenants (customer-visible trail).
        audit.Verify(a => a.LogAuditEntryAsync(
            TenantA, "DELETE", "DelegatedGroupAccess", UpnLower, "ga@vendor.example",
            It.IsAny<Dictionary<string, string>?>()), Times.Once);
        audit.Verify(a => a.LogAuditEntryAsync(
            TenantB, "DELETE", "DelegatedGroupAccess", UpnLower, "ga@vendor.example",
            It.IsAny<Dictionary<string, string>?>()), Times.Once);
    }

    // --- Group delete: every (former) assignee's streams are cut ---

    [Fact]
    public async Task DeleteGroupCore_DisconnectsEveryAssignee_AndAuditsPerTenant()
    {
        var (fn, repo, audit, signalR) = BuildGroupFn();
        var assignees = new List<TenantGroupAssignment>
        {
            new() { Upn = "one@partner.example", GroupId = GroupId },
            new() { Upn = "two@partner.example", GroupId = GroupId },
        };
        repo.Setup(r => r.GetTenantGroupAsync(GroupId)).ReturnsAsync(new TenantGroup
        {
            GroupId = GroupId,
            Name = "MSP Customers",
            TenantIds = new List<string> { TenantA },
            AssigneeCount = assignees.Count,
        });
        repo.Setup(r => r.GetGroupAssigneesAsync(GroupId)).ReturnsAsync(assignees);
        repo.Setup(r => r.DeleteTenantGroupAsync(GroupId)).ReturnsAsync(true);

        await fn.DeleteGroupCoreAsync(GroupId, "ga@vendor.example");

        Assert.Equal(new[]
        {
            SignalRGroupHelper.UserId(HomeTenant, "one@partner.example"),
            SignalRGroupHelper.UserId(HomeTenant, "two@partner.example"),
        }, signalR.DisconnectedUsers);
        audit.Verify(a => a.LogAuditEntryAsync(
            TenantA, "DELETE", "DelegatedGroupAccess", "*", "ga@vendor.example",
            It.IsAny<Dictionary<string, string>?>()), Times.Once);
    }

    // --- Group delete ends conferred Pro: every member of an OWNED group gets its grace anchor ---

    private const string OwnerTenant = "33333333-3333-3333-3333-333333333333";

    [Fact]
    public async Task DeleteGroupCore_OwnedGroup_RecordsLossForEveryMember_EvenWithoutAssignees()
    {
        var proConferral = RecordingProConferral();
        var (fn, repo, audit, _) = BuildGroupFn(proConferral.Object);
        var ownedGroupId = Constants.TenantGroupIds.ForHomeTenant(OwnerTenant);
        repo.Setup(r => r.GetTenantGroupAsync(ownedGroupId)).ReturnsAsync(new TenantGroup
        {
            GroupId = ownedGroupId,
            Name = "Customers of owner",
            OwnerTenantId = OwnerTenant,
            TenantIds = new List<string> { TenantA, TenantB, OwnerTenant },
            AssigneeCount = 0,
        });
        repo.Setup(r => r.DeleteTenantGroupAsync(ownedGroupId)).ReturnsAsync(true);

        await fn.DeleteGroupCoreAsync(ownedGroupId, "ga@vendor.example");

        // The anchor does not depend on assignees (no assignee ⇒ no access audit, but Pro still ends);
        // the owner itself is never a managed tenant of its own group.
        proConferral.Verify(p => p.RecordLossAsync(TenantA, OwnerTenant, "group-deleted"), Times.Once);
        proConferral.Verify(p => p.RecordLossAsync(TenantB, OwnerTenant, "group-deleted"), Times.Once);
        proConferral.Verify(p => p.RecordLossAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(2));
        VerifyNoAudit(audit);
    }

    [Fact]
    public async Task DeleteGroupCore_OperatorGroup_RecordsNoLoss()
    {
        var proConferral = RecordingProConferral();
        var (fn, repo, _, _) = BuildGroupFn(proConferral.Object);
        repo.Setup(r => r.GetTenantGroupAsync(GroupId)).ReturnsAsync(new TenantGroup
        {
            GroupId = GroupId,
            Name = "MSP Customers",
            TenantIds = new List<string> { TenantA },
            AssigneeCount = 0,
        });
        repo.Setup(r => r.DeleteTenantGroupAsync(GroupId)).ReturnsAsync(true);

        await fn.DeleteGroupCoreAsync(GroupId, "ga@vendor.example");

        proConferral.Verify(p => p.RecordLossAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    // --- Customer-visible audit rows name the group as the customer sees it, never internally ---

    [Theory]
    [InlineData(null, "Platform support")]
    [InlineData("Contoso Service Desk", "Contoso Service Desk")]
    public async Task UnassignCore_AuditNamesTheGroupByItsCustomerName(string? label, string expected)
    {
        var (fn, repo, audit, _) = BuildGroupFn();
        repo.Setup(r => r.GetTenantGroupAsync(GroupId)).ReturnsAsync(new TenantGroup
        {
            GroupId = GroupId,
            Name = "Internal MSP customers north",
            CustomerLabel = label,
            TenantIds = new List<string> { TenantA },
            AssigneeCount = 1,
        });
        repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(UpnLower))
            .ReturnsAsync(new List<TenantGroupAssignment> { new() { Upn = UpnLower, GroupId = GroupId } });
        repo.Setup(r => r.UnassignGroupAsync(UpnLower, GroupId)).ReturnsAsync(true);

        await fn.UnassignCoreAsync(GroupId, Upn, "ga@vendor.example");

        audit.Verify(a => a.LogAuditEntryAsync(
            TenantA, "DELETE", "DelegatedGroupAccess", UpnLower, "ga@vendor.example",
            It.Is<Dictionary<string, string>?>(d => d != null && d["Group"] == expected && d["GroupId"] == GroupId)), Times.Once);
    }

    // --- Group update: name and/or customer label (PATCH only what changes) ---

    [Theory]
    [InlineData(null, null, "name or customerLabel is required")]
    [InlineData("  ", null, "name must not be empty")]
    [InlineData("Renamed", null, null)]
    [InlineData(null, "", null)] // clears the label
    [InlineData(null, "Contoso Service Desk", null)]
    public void ValidateUpdateRequest_Shapes(string? name, string? label, string? expectedError)
        => Assert.Equal(expectedError,
            TenantGroupManagementFunction.ValidateUpdateRequest(new UpdateTenantGroupRequest { Name = name, CustomerLabel = label }));

    [Fact]
    public void ValidateUpdateRequest_LabelLongerThanCap_Rejected_TrimmedLengthCounts()
    {
        var atCap = "  " + new string('x', DelegationSelfService.CustomerLabelMaxLength) + "  ";
        Assert.Null(TenantGroupManagementFunction.ValidateUpdateRequest(new UpdateTenantGroupRequest { CustomerLabel = atCap }));

        var tooLong = new string('x', DelegationSelfService.CustomerLabelMaxLength + 1);
        Assert.NotNull(TenantGroupManagementFunction.ValidateUpdateRequest(new UpdateTenantGroupRequest { CustomerLabel = tooLong }));
    }

    [Fact]
    public async Task UpdateGroupCore_Label_OnOperatorGroup_WritesOnlyTheLabel_NoAudit()
    {
        var (fn, repo, audit, _) = BuildGroupFn();
        repo.Setup(r => r.GetTenantGroupAsync(GroupId)).ReturnsAsync(new TenantGroup { GroupId = GroupId, Name = "MSP Customers" });
        repo.Setup(r => r.UpdateTenantGroupAsync(GroupId, null, "Contoso Service Desk")).ReturnsAsync(true);

        var outcome = await fn.UpdateGroupCoreAsync(GroupId, new UpdateTenantGroupRequest { CustomerLabel = "Contoso Service Desk" }, "ga@vendor.example");

        Assert.Equal(TenantGroupManagementFunction.GroupUpdateOutcome.Updated, outcome);
        repo.Verify(r => r.UpdateTenantGroupAsync(GroupId, null, "Contoso Service Desk"), Times.Once);
        VerifyNoAudit(audit); // naming is not an access change
    }

    [Fact]
    public async Task UpdateGroupCore_Label_OnOwnedGroup_Refused_NothingWritten()
    {
        var (fn, repo, _, _) = BuildGroupFn();
        var ownedGroupId = Constants.TenantGroupIds.ForHomeTenant(OwnerTenant);
        repo.Setup(r => r.GetTenantGroupAsync(ownedGroupId)).ReturnsAsync(new TenantGroup { GroupId = ownedGroupId, Name = "partner.example", OwnerTenantId = OwnerTenant });

        var outcome = await fn.UpdateGroupCoreAsync(ownedGroupId, new UpdateTenantGroupRequest { CustomerLabel = "Anything" }, "ga@vendor.example");

        Assert.Equal(TenantGroupManagementFunction.GroupUpdateOutcome.LabelOnOwnedGroup, outcome);
        repo.Verify(r => r.UpdateTenantGroupAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task UpdateGroupCore_Label_UnknownGroup_NotFound()
    {
        var (fn, repo, _, _) = BuildGroupFn(); // default: no group

        var outcome = await fn.UpdateGroupCoreAsync(GroupId, new UpdateTenantGroupRequest { CustomerLabel = "Anything" }, "ga@vendor.example");

        Assert.Equal(TenantGroupManagementFunction.GroupUpdateOutcome.NotFound, outcome);
        repo.Verify(r => r.UpdateTenantGroupAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task UpdateGroupCore_RenameOnly_LeavesTheLabelAlone_MissIsNotFound()
    {
        var (fn, repo, _, _) = BuildGroupFn();
        repo.Setup(r => r.UpdateTenantGroupAsync(GroupId, "Renamed", null)).ReturnsAsync(true);

        Assert.Equal(TenantGroupManagementFunction.GroupUpdateOutcome.Updated,
            await fn.UpdateGroupCoreAsync(GroupId, new UpdateTenantGroupRequest { Name = "Renamed" }, "ga@vendor.example"));
        repo.Verify(r => r.UpdateTenantGroupAsync(GroupId, "Renamed", null), Times.Once);

        repo.Setup(r => r.UpdateTenantGroupAsync("tpl-missing", "Renamed", null)).ReturnsAsync(false);
        Assert.Equal(TenantGroupManagementFunction.GroupUpdateOutcome.NotFound,
            await fn.UpdateGroupCoreAsync("tpl-missing", new UpdateTenantGroupRequest { Name = "Renamed" }, "ga@vendor.example"));
    }

    // --- A Global Admin assigning into a tenant's self-service group gets the self-service rule ---

    [Fact]
    public async Task AssignToOwnedGroupCore_AppliesTheSelfServiceRule_AsTheGlobalAdmin()
    {
        var assignees = new FakeSelfServiceAssignees();
        var (fn, _, audit, _) = BuildGroupFn(assignees: assignees);

        var failure = await fn.AssignToOwnedGroupCoreAsync(
            OwnerTenant, UpnLower, Constants.DelegatedRoles.DelegatedReader, null, null, "ga@vendor.example");

        Assert.Null(failure);
        var assigned = Assert.Single(assignees.Assigned);
        Assert.Equal((OwnerTenant, UpnLower, "ga@vendor.example", DelegationSelfService.AssigneeReasons.GroupAssigned), assigned);
        VerifyNoAudit(audit); // the rule writes the customers' CREATE rows itself
    }

    [Fact]
    public async Task AssignToOwnedGroupCore_DelegatedAdminRole_IsRefused_RuleNotConsulted()
    {
        var assignees = new FakeSelfServiceAssignees();
        var (fn, _, _, _) = BuildGroupFn(assignees: assignees);

        var failure = await fn.AssignToOwnedGroupCoreAsync(
            OwnerTenant, UpnLower, Constants.DelegatedRoles.DelegatedAdmin, null, null, "ga@vendor.example");

        Assert.Equal(400, failure?.Status);
        Assert.Empty(assignees.Assigned);
    }

    [Theory]
    [InlineData("44444444-4444-4444-4444-444444444444", null)]
    [InlineData(null, "55555555-5555-5555-5555-555555555555")]
    [InlineData(OwnerTenant, "55555555-5555-5555-5555-555555555555")]
    public async Task AssignToOwnedGroupCore_ForeignHomeOrObjectId_IsRefused_RuleNotConsulted(string? homeTenantId, string? objectId)
    {
        var assignees = new FakeSelfServiceAssignees();
        var (fn, _, _, _) = BuildGroupFn(assignees: assignees);

        var failure = await fn.AssignToOwnedGroupCoreAsync(
            OwnerTenant, UpnLower, Constants.DelegatedRoles.DelegatedReader, homeTenantId, objectId, "ga@vendor.example");

        Assert.Equal(400, failure?.Status);
        Assert.Empty(assignees.Assigned);
    }

    [Fact]
    public async Task AssignToOwnedGroupCore_HomeNamingTheOwner_Passes()
    {
        var assignees = new FakeSelfServiceAssignees();
        var (fn, _, _, _) = BuildGroupFn(assignees: assignees);

        var failure = await fn.AssignToOwnedGroupCoreAsync(
            OwnerTenant, UpnLower, Constants.DelegatedRoles.DelegatedReader, OwnerTenant.ToUpperInvariant(), null, "ga@vendor.example");

        Assert.Null(failure);
        Assert.Single(assignees.Assigned);
    }

    [Theory]
    [InlineData(400, Constants.DelegationCodes.NotATenantMember)]
    [InlineData(403, Constants.DelegationCodes.DelegatedAdminNotAllowed)]
    [InlineData(409, Constants.DelegationCodes.IdentityBindingConflict)]
    public async Task AssignToOwnedGroupCore_RuleFailure_IsPassedThrough(int status, string code)
    {
        var assignees = new FakeSelfServiceAssignees { AssignFails = new DelegationFailure(status, code, "refused") };
        var (fn, _, _, _) = BuildGroupFn(assignees: assignees);

        var failure = await fn.AssignToOwnedGroupCoreAsync(
            OwnerTenant, UpnLower, Constants.DelegatedRoles.DelegatedReader, null, null, "ga@vendor.example");

        Assert.Equal(status, failure?.Status);
        Assert.Equal(code, failure?.Code);
    }
}
