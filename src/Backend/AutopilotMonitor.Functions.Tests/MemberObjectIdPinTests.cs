using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Push;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// D-456: a TenantAdmins row belongs to the account that first signs in under its UPN in its own tenant. These
/// tests pin the rule (<see cref="MemberObjectIdPin"/>), the caller-aware read every grant path uses
/// (<see cref="TenantAdminsService.GetTableMembershipAsync(string, string, AdminIdentity)"/>), the auth/me
/// snapshot and the claim fallback a re-created account keeps.
/// </summary>
public class MemberObjectIdPinTests
{
    private const string TenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenantId = "7b7b46b3-40c3-4f2f-9a1b-6d9f1a2b3c4e";
    private const string Upn = "first.admin@contoso.com";
    private const string Oid = "0b6f7a37-1111-4d61-9c93-0aa111111111";
    private const string OtherOid = "0b6f7a37-2222-4d61-9c93-0aa222222222";
    private const string AppKey = "app:0a0a0a0a-0000-0000-0000-000000000001";

    private static AdminIdentity Caller(string upn = Upn, string tenantId = TenantId, string oid = Oid) => new(upn, tenantId, oid);

    private static TenantMember Row(string? objectId = null, bool enabled = true, string upn = Upn) => new()
    {
        TenantId = TenantId,
        Upn = upn,
        Role = Constants.TenantRoles.Admin,
        IsEnabled = enabled,
        ObjectId = objectId,
    };

    private static (TenantAdminsService Sut, Mock<IAdminRepository> Repo) Build(TenantMember? row, bool enforce = true)
    {
        var repo = new Mock<IAdminRepository>();
        var rowUpn = row?.Upn ?? Upn;
        repo.Setup(r => r.GetTenantMemberAsync(TenantId, rowUpn)).ReturnsAsync(() => row);
        repo.Setup(r => r.GetTenantMembersAsync(TenantId))
            .ReturnsAsync(() => row == null ? new List<TenantMember>() : new List<TenantMember> { row });
        repo.PinsMembersLikeStorage();
        var sut = new TenantAdminsService(repo.Object, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<TenantAdminsService>.Instance, Mock.Of<IPushDeviceRevoker>(), Mock.Of<IMaintenanceRepository>(),
            new MemberObjectIdPin(enforce));
        return (sut, repo);
    }

    // ── The rule ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, true, true)]      // unpinned row
    [InlineData(Oid, true, true)]       // the caller's own pin
    [InlineData(OtherOid, true, false)] // another account, enforced
    [InlineData(OtherOid, false, true)] // another account, shadow mode
    public void Admits_follows_the_pin_and_the_mode(string? storedOid, bool enforce, bool admitted)
        => Assert.Equal(admitted, new MemberObjectIdPin(enforce).Admits(TenantId, Upn, storedOid, Oid));

    [Fact]
    public void The_object_id_comparison_ignores_case()
        => Assert.True(new MemberObjectIdPin(enforce: true).Admits(TenantId, Upn, Oid.ToUpperInvariant(), Oid));

    [Fact]
    public void RowCounts_needs_a_row_and_without_a_policy_any_row_counts()
    {
        Assert.False(MemberObjectIdPin.RowCounts(new MemberObjectIdPin(true), null, TenantId, Upn, Oid));
        Assert.True(MemberObjectIdPin.RowCounts(null, Row(OtherOid), TenantId, Upn, Oid));
        Assert.False(MemberObjectIdPin.RowCounts(new MemberObjectIdPin(true), Row(OtherOid), TenantId, Upn, Oid));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Enforce_reads_its_setting_and_is_on_by_default(string? setting, bool expected)
    {
        var values = new Dictionary<string, string?>();
        if (setting != null)
            values[MemberObjectIdPin.EnforceSetting] = setting;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var pin = new MemberObjectIdPin(config, new Lazy<OpsEventService>(() => throw new InvalidOperationException()),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MemberObjectIdPin>.Instance);

        Assert.Equal(expected, pin.Enforce);
    }

    [Fact]
    public async Task A_mismatch_is_reported_once_per_tenant_and_upn_within_the_window()
    {
        var events = new List<OpsEventEntry>();
        var opsRepo = new Mock<IOpsEventRepository>();
        opsRepo.Setup(r => r.SaveOpsEventAsync(It.IsAny<OpsEventEntry>()))
            .Callback<OpsEventEntry>(e => { lock (events) events.Add(e); })
            .Returns(Task.CompletedTask);
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance,
            new MemoryCache(new MemoryCacheOptions())) { CallBase = false };
        var ops = new OpsEventService(opsRepo.Object, NullLogger<OpsEventService>.Instance,
            TestNotifications.InertOpsAlertDispatch(adminConfig.Object));
        var pin = new MemberObjectIdPin(new ConfigurationBuilder().Build(), new Lazy<OpsEventService>(() => ops),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MemberObjectIdPin>.Instance);

        Assert.False(pin.Admits(TenantId, Upn, OtherOid, Oid));
        Assert.False(pin.Admits(TenantId, Upn, OtherOid, Oid));
        Assert.False(pin.Admits(TenantId, "second@contoso.com", OtherOid, Oid));

        await WaitForAsync(() => events.Count >= 2);
        await Task.Delay(50);
        lock (events)
        {
            Assert.Equal(2, events.Count);
            Assert.All(events, e => Assert.Equal(OpsEventTypes.MemberEntryBoundToOtherAccount, e.EventType));
            Assert.All(events, e => Assert.Equal(OpsEventSeverity.Warning, e.Severity));
        }
    }

    // ── The caller-aware read ─────────────────────────────────────────────────────

    [Fact]
    public async Task An_unpinned_row_is_pinned_to_the_caller_on_its_first_read()
    {
        var row = Row();
        var (sut, repo) = Build(row);

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.Enabled, lookup.State);
        Assert.False(lookup.BoundToOtherAccount);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(TenantId, Upn, Oid), Times.Once);
        Assert.Equal(Oid, row.ObjectId);
    }

    [Fact]
    public async Task The_callers_own_pin_admits_without_a_write()
    {
        var (sut, repo) = Build(Row(Oid));

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.Enabled, lookup.State);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_row_pinned_to_another_account_reads_as_absent_while_enforced()
    {
        var (sut, _) = Build(Row(OtherOid));

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.NotPresent, lookup.State);
        Assert.Null(lookup.Role);
        Assert.True(lookup.BoundToOtherAccount);
    }

    [Fact]
    public async Task In_shadow_mode_a_row_of_another_account_still_counts()
    {
        var (sut, _) = Build(Row(OtherOid), enforce: false);

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.Enabled, lookup.State);
        Assert.Equal(Constants.TenantRoles.Admin, lookup.Role!.Role);
        Assert.False(lookup.BoundToOtherAccount);
    }

    [Fact]
    public async Task A_disabled_row_is_pinned_too_so_its_deny_follows_the_account()
    {
        var row = Row(enabled: false);
        var (sut, repo) = Build(row);

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.Disabled, lookup.State);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(TenantId, Upn, Oid), Times.Once);
        Assert.Equal(Oid, row.ObjectId);
    }

    [Fact]
    public async Task A_disabled_row_of_another_account_is_no_deny_for_the_caller()
    {
        // The deny belonged to the previous account; for this one the row is absent and its claim decides.
        var (sut, _) = Build(Row(OtherOid, enabled: false));

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.NotPresent, lookup.State);
        Assert.True(lookup.BoundToOtherAccount);
    }

    [Fact]
    public async Task An_application_key_is_never_pinned()
    {
        var appRow = Row(upn: AppKey);
        var (sut, repo) = Build(appRow);

        var lookup = await sut.GetTableMembershipAsync(TenantId, AppKey, new AdminIdentity(AppKey, TenantId, Oid));

        Assert.Equal(TableMemberState.Enabled, lookup.State);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Null(appRow.ObjectId);
    }

    [Fact]
    public async Task Another_partition_is_never_pinned_or_compared()
    {
        // A Global Admin in view-as reads the viewed tenant: the same UPN there may be someone else's entry.
        var row = Row(OtherOid);
        var (sut, repo) = Build(row);

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller(tenantId: OtherTenantId));

        Assert.Equal(TableMemberState.Enabled, lookup.State);
        Assert.False(lookup.BoundToOtherAccount);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Another_persons_row_is_never_pinned()
    {
        var row = Row();
        var (sut, repo) = Build(row);

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller(upn: "someone.else@contoso.com"));

        Assert.Equal(TableMemberState.Enabled, lookup.State);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Null(row.ObjectId);
    }

    [Fact]
    public async Task A_concurrent_pin_by_another_account_wins_and_the_caller_reads_absent()
    {
        var (sut, repo) = Build(Row());
        repo.Setup(r => r.TryPinTenantMemberObjectIdAsync(TenantId, Upn, Oid)).ReturnsAsync(Row(OtherOid));

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.NotPresent, lookup.State);
        Assert.True(lookup.BoundToOtherAccount);
    }

    [Fact]
    public async Task A_row_that_vanished_before_the_pin_reads_as_absent()
    {
        var (sut, repo) = Build(Row());
        repo.Setup(r => r.TryPinTenantMemberObjectIdAsync(TenantId, Upn, Oid)).ReturnsAsync((TenantMember?)null);

        var lookup = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.NotPresent, lookup.State);
        Assert.False(lookup.BoundToOtherAccount);
    }

    [Fact]
    public async Task A_cached_row_of_another_account_is_still_refused()
    {
        var (sut, repo) = Build(Row(OtherOid));

        await sut.GetTableMembershipAsync(TenantId, Upn, Caller());
        var second = await sut.GetTableMembershipAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.NotPresent, second.State);
        repo.Verify(r => r.GetTenantMemberAsync(TenantId, Upn), Times.Once);
    }

    [Fact]
    public async Task The_caller_free_read_keeps_the_rule_before_the_pin()
    {
        // Only the application-key check of the client-app binding uses it.
        var (sut, repo) = Build(Row(OtherOid));

        var (state, role) = await sut.GetTableMembershipAsync(TenantId, Upn);

        Assert.Equal(TableMemberState.Enabled, state);
        Assert.NotNull(role);
        repo.Verify(r => r.TryPinTenantMemberObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    // ── auth/me snapshot ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_snapshot_pins_the_callers_unpinned_row()
    {
        var row = Row();
        var (sut, _) = Build(row);

        var (state, role, hasMembers, bound) = await sut.GetMembershipSnapshotAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.Enabled, state);
        Assert.Equal(Constants.TenantRoles.Admin, role!.Role);
        Assert.True(hasMembers);
        Assert.False(bound);
        Assert.Equal(Oid, row.ObjectId);
    }

    [Fact]
    public async Task The_snapshot_refuses_a_row_of_another_account_but_still_counts_it_as_a_member()
    {
        // Still a member row: a stale entry must not hand the next sign-in the first-user admin seat.
        var (sut, _) = Build(Row(OtherOid));

        var (state, role, hasMembers, bound) = await sut.GetMembershipSnapshotAsync(TenantId, Upn, Caller());

        Assert.Equal(TableMemberState.NotPresent, state);
        Assert.Null(role);
        Assert.True(hasMembers);
        Assert.True(bound);
    }

    // ── The claim fallback ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_row_of_another_account_leaves_the_app_role_claim_to_decide()
    {
        var (tenantAdmins, _) = Build(Row(OtherOid));
        var configRepo = new Mock<IConfigRepository>();
        configRepo.Setup(r => r.GetTenantConfigurationAsync(TenantId))
            .ReturnsAsync(new TenantConfiguration { TenantId = TenantId, EntraAppRolesEnabled = true });
        var resolver = new TenantMemberRoleResolver(tenantAdmins, new TenantConfigurationService(
            configRepo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions())));

        var resolution = await resolver.ResolveAsync(TenantId, Upn, new[] { Constants.TenantRoles.Operator }, Caller());

        Assert.Equal(Constants.TenantRoles.Operator, resolution.Role?.Role);
        Assert.True(resolution.BoundToOtherAccount);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition() && !timeout.IsCancellationRequested)
            await Task.Delay(10);
    }
}
