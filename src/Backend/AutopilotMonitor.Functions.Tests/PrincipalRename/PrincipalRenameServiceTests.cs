using System.Text.Json;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using AutopilotMonitor.Functions.Tests.Storage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>
/// The move protocol of D-456. Most cases run against the in-memory store and the real store on Azurite alike; the
/// windows between read and write (revoke, change, a second run, a crash) are driven through the intercepting store.
/// </summary>
[Trait("Category", Azurite.Category)]
public class PrincipalRenameServiceTests
{
    private const string Tid = "11111111-0000-0000-0000-00000000000a";
    private const string OtherTid = "11111111-0000-0000-0000-00000000000b";
    private const string ManagedTid = "11111111-0000-0000-0000-00000000000c";
    private const string GroupTid1 = "11111111-0000-0000-0000-00000000000d";
    private const string GroupTid2 = "11111111-0000-0000-0000-00000000000e";
    private const string Oid = "22222222-0000-0000-0000-00000000000a";
    private const string OtherOid = "22222222-0000-0000-0000-00000000000b";
    private const string A = "adm.person@old.example";
    private const string Older = "adm.person@older.example";
    private const string N = "adm.person@new.example";
    private const string Group = "0123456789abcdef0123456789abcdef";

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Earlier = new(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTime FreshToken = Start.UtcDateTime.AddMinutes(-5);

    private static AdminIdentity Caller(string upn = N) => new(upn, Tid, Oid);

    // ── Rows ─────────────────────────────────────────────────────────────────

    private static TableEntity Row(string pk, string rk, params (string Key, object Value)[] columns)
    {
        var row = new TableEntity(pk, rk);
        foreach (var (key, value) in columns)
            row[key] = value;
        return row;
    }

    private static TableEntity Binding(string upn, string tenantId, string objectId, DateTimeOffset? renamedAt = null)
    {
        var row = Row(AdminIdentityBindingEntity.Partition, upn, ("Upn", upn), ("TenantId", tenantId), ("ObjectId", objectId),
            ("BoundBy", "operator@ops.example"), ("BoundDate", Earlier));
        if (objectId.Length > 0)
            row["ObjectIdPinnedDate"] = Earlier;
        if (renamedAt.HasValue)
        {
            row["RenamedFrom"] = "someone@before.example";
            row["RenamedAt"] = renamedAt.Value;
        }
        return row;
    }

    private static TableEntity GlobalAdmin(string upn, string role = Constants.GlobalRoles.GlobalAdmin, bool enabled = true)
        => Row(GlobalAdminEntity.Partition, upn, ("Upn", upn), ("Role", role), ("IsEnabled", enabled), ("AddedBy", "operator@ops.example"), ("AddedDate", Earlier));

    private static TableEntity McpUser(string upn, string plan, bool enabled = true)
        => Row(McpUserEntity.Partition, upn, ("Upn", upn), ("UsagePlan", plan), ("IsEnabled", enabled), ("AddedBy", "operator@ops.example"), ("AddedDate", Earlier));

    private static TableEntity Member(string tenantId, string upn, string? objectId, string role = Constants.TenantRoles.Admin, bool enabled = true)
    {
        var row = Row(tenantId, upn, ("TenantId", tenantId), ("Upn", upn), ("Role", role), ("IsEnabled", enabled),
            ("CanManageBootstrapTokens", true), ("AddedBy", "admin@customer.example"), ("AddedDate", Earlier));
        if (objectId != null)
        {
            row["ObjectId"] = objectId;
            row["ObjectIdPinnedDate"] = Earlier;
        }
        return row;
    }

    private static TableEntity Delegation(string upn, string managedTenantId, bool enabled = true)
        => Row(upn, managedTenantId, ("Upn", upn), ("TenantId", managedTenantId), ("Role", Constants.DelegatedRoles.DelegatedAdmin),
            ("IsEnabled", enabled), ("Status", Constants.DelegatedStatus.Active), ("GrantedBy", "operator@ops.example"), ("GrantedDate", Earlier));

    private static TableEntity Assignment(string upn, string groupId, string role = Constants.DelegatedRoles.DelegatedReader, bool enabled = true)
        => Row(upn, groupId, ("Upn", upn), ("GroupId", groupId), ("Role", role), ("IsEnabled", enabled),
            ("AssignedBy", "operator@ops.example"), ("AssignedDate", Earlier));

    /// <summary>Every row an account with a binding can hold.</summary>
    private static async Task SeedAccountAsync(Harness h, string upn = A)
    {
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(upn, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(upn, Constants.GlobalRoles.GlobalReader));
        await h.Fixture.SeedAsync(RenameTable.McpUsers, McpUser(upn, "unlimited", enabled: false));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, upn, Oid, Constants.TenantRoles.Operator));
        await h.Fixture.SeedAsync(RenameTable.DelegatedAdmins, Delegation(upn, ManagedTid));
        await h.Fixture.SeedAsync(RenameTable.TenantGroupAssignments, Assignment(upn, Group, enabled: false));
    }

    /// <summary>Where each row of <see cref="SeedAccountAsync"/> lives for <paramref name="upn"/>.</summary>
    private static IEnumerable<(RenameTable Table, string Pk, string Rk)> AccountRows(string upn) => new[]
    {
        (RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, upn),
        (RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, upn),
        (RenameTable.McpUsers, McpUserEntity.Partition, upn),
        (RenameTable.TenantAdmins, Tid, upn),
        (RenameTable.DelegatedAdmins, upn, ManagedTid),
        (RenameTable.TenantGroupAssignments, upn, Group),
    };

    // ── The move ─────────────────────────────────────────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_binding_anchor_moves_every_row_of_the_account_as_it_was(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));

        var binding = (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!;
        Assert.Equal(N, binding.GetString("Upn"));
        Assert.Equal(Tid, binding.GetString("TenantId"));
        Assert.Equal(Oid, binding.GetString("ObjectId"));
        Assert.Equal("operator@ops.example", binding.GetString("BoundBy"));
        Assert.Equal(A, binding.GetString("RenamedFrom"));
        Assert.Equal(Start.UtcDateTime, RenameRows.Utc(binding, "RenamedAt"));

        var globalAdmin = (await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N))!;
        Assert.Equal(Constants.GlobalRoles.GlobalReader, globalAdmin.GetString("Role"));
        Assert.Equal(N, globalAdmin.GetString("Upn"));

        var mcp = (await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N))!;
        Assert.False(mcp.GetBoolean("IsEnabled"));
        Assert.Equal("unlimited", mcp.GetString("UsagePlan"));

        var member = (await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N))!;
        Assert.Equal(Constants.TenantRoles.Operator, member.GetString("Role"));
        Assert.True(member.GetBoolean("CanManageBootstrapTokens"));
        Assert.Equal(Oid, member.GetString("ObjectId"));
        Assert.Equal(Start.UtcDateTime, RenameRows.Utc(member, "RenamedAt"));

        var delegation = (await h.Fixture.GetAsync(RenameTable.DelegatedAdmins, N, ManagedTid))!;
        Assert.Equal(Constants.DelegatedRoles.DelegatedAdmin, delegation.GetString("Role"));
        Assert.Equal(A, delegation.GetString("RenamedFrom"));

        var assignment = (await h.Fixture.GetAsync(RenameTable.TenantGroupAssignments, N, Group))!;
        Assert.False(assignment.GetBoolean("IsEnabled"));
        Assert.Equal(N, assignment.GetString("Upn"));
    }

    [Fact]
    public async Task A_move_is_audited_in_every_affected_tenant_and_reported_once()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedAccountAsync(h);
        h.GroupTenants[Group] = new List<string> { GroupTid1, GroupTid2 };

        await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(new[]
            {
                (Tid, "TenantAdmin"), (ManagedTid, "DelegatedAdmin"), (GroupTid1, "DelegatedGroupAccess"),
                (GroupTid2, "DelegatedGroupAccess"), (Tid, "AdminIdentityBinding"),
            },
            h.Audits.Select(a => (a.TenantId, a.EntityType)));
        Assert.All(h.Audits, a =>
        {
            Assert.Equal("UPDATE", a.Action);
            Assert.Equal(N, a.EntityId);
            Assert.Equal("system", a.PerformedBy);
            Assert.Equal(A, a.Details!["PreviousUpn"]);
            Assert.Equal("UpnChanged", a.Details["Reason"]);
            Assert.Equal("Moved", a.Details["Result"]);
        });

        var renamed = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, renamed.Severity); // a Global Admin row moved
        Assert.Equal(new[] { $"{Tid}:{A}" }, h.SignalR.DisconnectedUsers);
    }

    [Fact]
    public async Task Both_upns_are_forgotten_in_every_role_cache_even_when_the_move_fails()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedAccountAsync(h);
        var keys = new[] { A, N }.SelectMany(upn => new[]
        {
            PrincipalCacheKeys.MemberState(Tid, upn), PrincipalCacheKeys.GlobalRole(upn), PrincipalCacheKeys.IdentityBinding(upn),
            PrincipalCacheKeys.DelegatedScope(upn), PrincipalCacheKeys.McpUser(upn),
        }).Append(DelegatedSlotService.CacheKey(Tid)).ToList();
        foreach (var key in keys)
            h.Cache.Set(key, "stale");
        h.Fixture.Store.BeforeWrite = w => w.Table == RenameTable.McpUsers ? throw new IOException("storage down") : Task.CompletedTask;

        await Assert.ThrowsAsync<IOException>(() => h.Service().FollowAsync(Caller(), FreshToken));

        Assert.All(keys, key => Assert.False(h.Cache.TryGetValue(key, out _), key));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_member_anchor_moves_the_member_row_and_nothing_cross_tenant(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        // The binding was never used, so it is no anchor: nothing proves the Global Admin row is this account's.
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, ""));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid));

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, A));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Unpinned_rows_other_tenants_and_application_keys_are_no_anchors(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, ""));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, objectId: null));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(Older, OtherTid, Oid)); // the same oid in another tenant is another identity
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, "app:client-1", Oid));

        Assert.Empty((await h.Service().FollowAsync(Caller(), FreshToken)).Aliases);
        Assert.Empty((await h.Service().FollowAsync(new AdminIdentity("app:client-2", Tid, Oid), FreshToken)).Aliases);
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Several_previous_upns_move_one_after_the_other(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, Older, Oid));

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(new[] { (A, RenameStatus.Moved), (Older, RenameStatus.Moved) }, outcome.Aliases.Select(a => (a.PreviousUpn, a.Status)));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, Older));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Rows_the_new_upn_already_has_win_and_the_previous_rows_go(string store)
    {
        // The hand-made double: someone re-created the binding and the group seat under the new UPN, and the customer
        // admin added the member again; the previous rows still exist.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.TenantGroupAssignments, Assignment(N, Group, Constants.DelegatedRoles.DelegatedAdmin));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, objectId: null, Constants.TenantRoles.Admin));
        h.GroupTenants[Group] = new List<string> { GroupTid1 };

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
        var assignment = (await h.Fixture.GetAsync(RenameTable.TenantGroupAssignments, N, Group))!;
        Assert.Equal(Constants.DelegatedRoles.DelegatedAdmin, assignment.GetString("Role"));
        Assert.True(assignment.GetBoolean("IsEnabled"));
        var member = (await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N))!;
        Assert.Equal(Constants.TenantRoles.Admin, member.GetString("Role"));
        Assert.Equal(Oid, member.GetString("ObjectId"));
        Assert.Equal(Start.UtcDateTime, RenameRows.Utc(member, "RenamedAt"));
        var binding = (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!;
        Assert.Equal(Start.UtcDateTime, RenameRows.Utc(binding, "RenamedAt"));

        Assert.Equal("MergedIntoExisting", h.Audits.Single(a => a.EntityType == "DelegatedGroupAccess").Details!["Result"]);
        Assert.Equal("MergedIntoExisting", h.Audits.Single(a => a.EntityType == "TenantAdmin").Details!["Result"]);
        Assert.Equal("MergedIntoExisting", h.Audits.Single(a => a.EntityType == "AdminIdentityBinding").Details!["Result"]);
        Assert.Equal("Moved", h.Audits.Single(a => a.EntityType == "DelegatedAdmin").Details!["Result"]);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_disabled_row_losing_to_an_enabled_one_reports_a_warning(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid, enabled: false));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, objectId: null));

        await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.True((await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N))!.GetBoolean("IsEnabled"));
        var renamed = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, renamed.Severity);
        Assert.True(Json(renamed).GetProperty("summary").GetProperty("lockFell").GetBoolean());
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_member_row_pinned_to_another_account_is_never_overwritten(string store)
    {
        // Chain or swap: the new UPN's row belongs to an account that has not signed in under its own new name yet.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, OtherOid, Constants.TenantRoles.Operator));

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(RenameStatus.Incomplete, Assert.Single(outcome.Aliases).Status);
        Assert.Equal(Oid, (await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, A))!.GetString("ObjectId"));
        var other = (await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N))!;
        Assert.Equal(OtherOid, other.GetString("ObjectId"));
        Assert.Equal(Constants.TenantRoles.Operator, other.GetString("Role"));
        await WaitForAsync(() => h.Events.Any(e => e.EventType == OpsEventTypes.MemberEntryBoundToOtherAccount));
    }

    // ── Preconditions: the new UPN belongs to someone else ───────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_new_upn_bound_to_another_identity_refuses_the_move_without_writing(string store)
    {
        foreach (var foreign in new[] { Binding(N, OtherTid, ""), Binding(N, Tid, OtherOid) })
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedAccountAsync(h);
            await h.Fixture.SeedAsync(RenameTable.IdentityBindings, foreign);

            var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

            var alias = Assert.Single(outcome.Aliases);
            Assert.Equal((RenameStatus.Refused, "TargetBoundToOtherIdentity"), (alias.Status, alias.Reason));
            Assert.Empty(h.Fixture.Store.Writes);
            foreach (var (table, pk, rk) in AccountRows(A))
                Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
            var refused = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
            Assert.Equal(OpsEventSeverity.Critical, refused.Severity);
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_new_binding_never_unlocks_rows_the_new_upn_already_holds(string store)
    {
        // The trial-tenant attack: an account with an anchored binding is renamed onto a Global Admin's UPN whose row
        // has no binding. Creating one for the attacker would hand over the role.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(N));

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal((RenameStatus.Refused, "TargetHoldsCrossTenantRows"), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
    }

    [Fact]
    public async Task A_refusal_is_reported_once_per_hour_and_account()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, OtherTid, OtherOid));
        var service = h.Service();

        await service.FollowAsync(Caller(), FreshToken);
        await service.FollowAsync(Caller(), FreshToken);

        Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
    }

    // ── Windows between read and write ───────────────────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_revoke_just_before_each_write_wins(string store)
    {
        foreach (var target in new[] { RenameTable.GlobalAdmins, RenameTable.TenantAdmins, RenameTable.DelegatedAdmins, RenameTable.TenantGroupAssignments })
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedAccountAsync(h);
            var (_, pk, rk) = AccountRows(A).Single(r => r.Table == target);
            h.Fixture.Store.BeforeWrite = async w =>
            {
                if (w.Table == target && w.RowKey == rk && w.PartitionKey == pk)
                    await h.Fixture.RemoveAsync(target, pk, rk);
            };

            await h.Service().FollowAsync(Caller(), FreshToken);

            var (_, npk, nrk) = AccountRows(N).Single(r => r.Table == target);
            Assert.Null(await h.Fixture.GetAsync(target, pk, rk));
            Assert.Null(await h.Fixture.GetAsync(target, npk, nrk));
            // Everything else still moved.
            Assert.NotNull(await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N));
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_change_just_before_the_write_moves_the_changed_row(string store)
    {
        foreach (var target in new[] { RenameTable.GlobalAdmins, RenameTable.TenantAdmins, RenameTable.DelegatedAdmins })
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedAccountAsync(h);
            var (_, pk, rk) = AccountRows(A).Single(r => r.Table == target);
            var changed = false;
            h.Fixture.Store.BeforeWrite = async w =>
            {
                if (!changed && w.Table == target && w.RowKey == rk && w.PartitionKey == pk)
                {
                    changed = true;
                    await h.Fixture.ChangeAsync(target, pk, rk, "IsEnabled", false); // an admin disables it
                }
            };

            await h.Service().FollowAsync(Caller(), FreshToken);

            var (_, npk, nrk) = AccountRows(N).Single(r => r.Table == target);
            Assert.False((await h.Fixture.GetAsync(target, npk, nrk))!.GetBoolean("IsEnabled"));
            Assert.Null(await h.Fixture.GetAsync(target, pk, rk));
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_member_row_added_again_in_the_window_stays_with_its_new_owner(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid));
        var readded = false;
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (!readded && w.Table == RenameTable.TenantAdmins)
            {
                readded = true;
                await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, objectId: null)); // re-added: pin reset
            }
        };

        await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Null((await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, A))!.GetString("ObjectId"));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Two_concurrent_runs_move_every_row_once_and_audit_it_once(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        h.GroupTenants[Group] = new List<string> { GroupTid1 };
        h.Fixture.Store.BeforeWrite = async _ => await Task.Yield(); // let the two runs interleave at every write

        await Task.WhenAll(
            Task.Run(() => h.Service().FollowAsync(Caller(), FreshToken)),
            Task.Run(() => h.Service().FollowAsync(Caller(), FreshToken)));

        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
        foreach (var (table, pk, rk) in AccountRows(N))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        Assert.Equal(new[] { "AdminIdentityBinding", "DelegatedAdmin", "DelegatedGroupAccess", "TenantAdmin" },
            h.Audits.Select(a => a.EntityType).OrderBy(t => t, StringComparer.Ordinal));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_run_overtaken_at_any_read_by_a_complete_second_run_never_refuses_or_doubles(string store)
    {
        // The second run pauses at its k-th read while the first one moves everything. Whatever it read before the pause
        // is stale afterwards: it must neither take the first run's moved rows for rows of the new UPN (a false V2
        // refusal) nor write anything twice.
        int reads;
        await using (var clean = await Harness.CreateAsync(store))
        {
            await SeedAccountAsync(clean);
            var counting = new InterceptingRenameStore(clean.Fixture.Store);
            var count = 0;
            counting.BeforeRead = () => { Interlocked.Increment(ref count); return Task.CompletedTask; };
            await clean.Service(counting).FollowAsync(Caller(), FreshToken);
            reads = count;
        }

        for (var pauseAt = 1; pauseAt <= reads; pauseAt++)
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedAccountAsync(h);
            h.GroupTenants[Group] = new List<string> { GroupTid1 };
            var second = new InterceptingRenameStore(h.Fixture.Store);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var seen = 0;
            var at = pauseAt;
            second.BeforeRead = async () =>
            {
                if (Interlocked.Increment(ref seen) == at)
                {
                    paused.TrySetResult();
                    await resume.Task;
                }
            };

            var secondRun = Task.Run(() => h.Service(second).FollowAsync(Caller(), FreshToken));
            await Task.WhenAny(paused.Task, secondRun);
            await h.Service().FollowAsync(Caller(), FreshToken);
            resume.TrySetResult();
            await secondRun;

            Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
            foreach (var (table, pk, rk) in AccountRows(A))
                Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
            foreach (var (table, pk, rk) in AccountRows(N))
                Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
            Assert.Equal(4, h.Audits.Count);
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_row_that_cannot_be_recreated_raises_a_critical_event_with_the_whole_row(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.DelegatedAdmins, Delegation(A, ManagedTid, enabled: false));
        h.Fixture.Store.BeforeWrite = w => w.Operation == "Insert" && w.Table == RenameTable.DelegatedAdmins
            ? throw new IOException("storage down")
            : Task.CompletedTask;

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service().FollowAsync(Caller(), FreshToken));

        // Fail closed: the delegation is gone under both UPNs, and the event carries it for a restore.
        Assert.Null(await h.Fixture.GetAsync(RenameTable.DelegatedAdmins, A, ManagedTid));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.DelegatedAdmins, N, ManagedTid));
        var refused = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        var details = Json(refused);
        Assert.Equal("RecreateFailed", details.GetProperty("reason").GetString());
        var row = details.GetProperty("details").GetProperty("row");
        Assert.Equal(A, row.GetProperty("PartitionKey").GetString());
        Assert.Equal(ManagedTid, row.GetProperty("RowKey").GetString());
        Assert.False(row.GetProperty("IsEnabled").GetBoolean());
        // The previous binding stays: the next request resumes from it.
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_binding_rebound_during_the_move_stops_it_with_a_critical_event(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (w.Operation == "Delete" && w.Table == RenameTable.IdentityBindings)
                await h.Fixture.ChangeAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A, "BoundBy", "operator2@ops.example");
        };

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal((RenameStatus.Refused, "BindingChangedDuringMove"), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.Contains(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused && e.Severity == OpsEventSeverity.Critical);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_run_that_dies_after_any_write_is_completed_by_the_next_one(string store)
    {
        int writes;
        await using (var clean = await Harness.CreateAsync(store))
        {
            await SeedAccountAsync(clean);
            await clean.Service().FollowAsync(Caller(), FreshToken);
            writes = clean.Fixture.Store.Writes.Count;
        }
        Assert.True(writes >= 9, $"expected a write per row, saw {writes}");

        for (var dieAt = 1; dieAt <= writes; dieAt++)
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedAccountAsync(h);
            var seen = 0;
            var dieAtWrite = dieAt;
            h.Fixture.Store.BeforeWrite = _ => Interlocked.Increment(ref seen) >= dieAtWrite
                ? throw new IOException("the instance died")
                : Task.CompletedTask;
            await Assert.ThrowsAnyAsync<Exception>(() => h.Service().FollowAsync(Caller(), FreshToken));

            h.Fixture.Store.BeforeWrite = null;
            await h.Service().FollowAsync(Caller(), FreshToken);

            // Every row ends under the new UPN, except one the dead run had deleted and could not re-create: that one is
            // in the Critical event (fail closed, restorable). Nothing stays under the previous UPN.
            var lost = h.Events.Where(e => e.EventType == OpsEventTypes.PrincipalRenameRefused)
                .Select(e => Json(e).GetProperty("details").GetProperty("row"))
                .Select(row => (row.GetProperty("PartitionKey").GetString(), row.GetProperty("RowKey").GetString()))
                .ToList();
            foreach (var ((table, pk, rk), (_, npk, nrk)) in AccountRows(A).Zip(AccountRows(N)))
            {
                Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
                Assert.True(await h.Fixture.GetAsync(table, npk, nrk) != null || lost.Contains((pk, rk)),
                    $"after dying at write {dieAtWrite}: {table} row neither moved nor reported");
            }
        }
    }

    // ── The brake ────────────────────────────────────────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task An_old_token_never_moves_the_account_back(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        await h.Service().FollowAsync(Caller(), FreshToken);

        // The old tab still sends a token from before the rename; one without iat is no better.
        Assert.Equal(RenameStatus.Braked, (await h.Service().FollowAsync(Caller(A), Start.UtcDateTime.AddHours(-2))).Aliases.Single().Status);
        Assert.Equal(RenameStatus.Braked, (await h.Service().FollowAsync(Caller(A), null)).Aliases.Single().Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));

        // A token issued an hour after the move under the previous name is a rename back.
        h.Clock.SetUtcNow(Start.AddHours(2));
        var back = await h.Service().FollowAsync(Caller(A), Start.UtcDateTime.AddHours(1).AddMinutes(1));

        Assert.Equal(RenameStatus.Moved, back.Aliases.Single().Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        var second = h.Events.Where(e => e.EventType == OpsEventTypes.PrincipalRenamed).Last();
        Assert.True(Json(second).GetProperty("summary").GetProperty("repeatedMove").GetBoolean());
        Assert.Equal(OpsEventSeverity.Warning, second.Severity);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task The_brake_also_holds_when_the_new_upn_already_had_the_rows(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, Oid));
        await h.Service().FollowAsync(Caller(), FreshToken);

        var back = await h.Service().FollowAsync(Caller(A), Start.UtcDateTime.AddMinutes(-30));

        Assert.Equal(RenameStatus.Braked, back.Aliases.Single().Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, A));
    }

    // ── Push devices ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Push_devices_of_the_account_name_the_new_upn()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid));
        h.Devices.AddRange(new[]
        {
            new PushDevice { Scope = Tid, DeviceId = "own-tenant", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = Tid },
            new PushDevice { Scope = Constants.Push.PlatformScope, DeviceId = "own-platform", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = Tid },
            new PushDevice { Scope = Tid, DeviceId = "other-account", OwnerUpn = A, OwnerObjectId = OtherOid, OwnerHomeTenantId = Tid },
            new PushDevice { Scope = Constants.Push.PlatformScope, DeviceId = "other-tenant", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = OtherTid },
        });

        await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(new[] { N, N, A, A }, h.Devices.Select(d => d.OwnerUpn));
    }

    // ── Switches ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Off", null)]
    [InlineData(null, OtherTid)]
    [InlineData("Dry-Run", null)]
    public async Task Nothing_happens_while_the_switch_is_off_for_the_caller(string? mode, string? tenants)
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode, tenants);
        await SeedAccountAsync(h);

        Assert.Empty((await h.Service().FollowAsync(Caller(), FreshToken)).Aliases);
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
    }

    [Fact]
    public async Task The_canary_list_lets_its_tenants_through()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: null, tenants: $"{OtherTid}, {Tid.ToUpperInvariant()}");
        await SeedAccountAsync(h);

        Assert.Equal(RenameStatus.Moved, (await h.Service().FollowAsync(Caller(), FreshToken)).Aliases.Single().Status);
    }

    [Fact]
    public async Task A_dry_run_reports_the_whole_move_and_writes_nothing()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "dryrun");
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.TenantGroupAssignments, Assignment(N, Group));
        h.Devices.Add(new PushDevice { Scope = Tid, DeviceId = "d1", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = Tid });
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal(RenameStatus.DryRun, outcome.Aliases.Single().Status);
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.Equal(A, h.Devices.Single().OwnerUpn);
        Assert.Empty(h.Audits);
        var report = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        var details = Json(report);
        Assert.True(details.GetProperty("dryRun").GetBoolean());
        var summary = details.GetProperty("summary");
        Assert.Equal(new[] { "GlobalAdmins", "McpUsers", $"DelegatedAdmins:{ManagedTid}", "TenantAdmins" },
            summary.GetProperty("wouldMove").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(new[] { "IdentityBindings", $"TenantGroupAssignments:{Group}" },
            summary.GetProperty("targetWins").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(1, summary.GetProperty("pushDevices").GetInt32());
    }

    [Fact]
    public async Task A_dry_run_reports_a_refusal_as_a_warning_not_as_a_critical_event()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "DryRun");
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, OtherTid, OtherOid));

        var outcome = await h.Service().FollowAsync(Caller(), FreshToken);

        Assert.Equal((RenameStatus.Refused, "TargetBoundToOtherIdentity"), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        var report = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, report.Severity);
        Assert.Equal("TargetBoundToOtherIdentity", Json(report).GetProperty("summary").GetProperty("wouldRefuse").GetString());
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory]
    [InlineData(null, PrincipalRenameMode.On)]
    [InlineData("", PrincipalRenameMode.On)]
    [InlineData("On", PrincipalRenameMode.On)]
    [InlineData("dryrun", PrincipalRenameMode.DryRun)]
    [InlineData(" OFF ", PrincipalRenameMode.Off)]
    [InlineData("Dry-Run", PrincipalRenameMode.Off)]
    [InlineData("1", PrincipalRenameMode.Off)]
    public void An_unreadable_mode_switches_the_feature_off(string? value, PrincipalRenameMode expected)
        => Assert.Equal(expected, PrincipalRenameService.ParseMode(value));

    // ── Harness ──────────────────────────────────────────────────────────────

    private static JsonElement Json(OpsEventEntry entry) => JsonDocument.Parse(entry.Details!).RootElement;

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    internal sealed record AuditCall(string TenantId, string Action, string EntityType, string EntityId, string PerformedBy, Dictionary<string, string>? Details);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly IConfiguration _configuration;

        private Harness(RenameStoreFixture fixture, string? mode, string? tenants)
        {
            Fixture = fixture;
            var settings = new Dictionary<string, string?>();
            if (mode != null)
                settings[PrincipalRenameService.ModeSetting] = mode;
            if (tenants != null)
                settings[PrincipalRenameService.TenantsSetting] = tenants;
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        }

        public static async Task<Harness> CreateAsync(string store, string? mode = null, string? tenants = null)
            => new(await RenameStoreFixture.CreateAsync(store), mode, tenants);

        public RenameStoreFixture Fixture { get; }
        public List<OpsEventEntry> Events { get; } = new();
        public List<AuditCall> Audits { get; } = new();
        public FakeSignalRNotificationService SignalR { get; } = new();
        public List<PushDevice> Devices { get; } = new();
        public Dictionary<string, List<string>> GroupTenants { get; } = new();
        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public TestTimeProvider Clock { get; } = new(Start);

        /// <summary>A service as a fresh instance would build it; all of them share the store, the cache and the sinks.</summary>
        public PrincipalRenameService Service(IPrincipalRenameStore? store = null)
        {
            var admins = new Mock<IAdminRepository>();
            admins.Setup(a => a.GetGroupTenantsAsync(It.IsAny<string>()))
                .ReturnsAsync((string groupId) => GroupTenants.TryGetValue(groupId, out var tenants) ? tenants.ToList() : new List<string>());

            var push = new Mock<IPushDeviceRepository>();
            push.Setup(p => p.GetDevicesAsync(It.IsAny<string>()))
                .ReturnsAsync((string scope) => Devices.Where(d => d.Scope == scope).Select(Copy).ToList());
            push.Setup(p => p.MutateDeviceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<PushDevice, IReadOnlyDictionary<string, object?>?>>()))
                .ReturnsAsync((string scope, string deviceId, Func<PushDevice, IReadOnlyDictionary<string, object?>?> patch) =>
                {
                    var device = Devices.Single(d => d.Scope == scope && d.DeviceId == deviceId);
                    var changes = patch(Copy(device));
                    if (changes == null || changes.Count == 0)
                        return false;
                    if (changes.TryGetValue(nameof(PushDevice.OwnerUpn), out var owner))
                        device.OwnerUpn = (string)owner!;
                    return true;
                });

            var audit = new Mock<IMaintenanceRepository>();
            audit.Setup(a => a.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()))
                .ReturnsAsync((string tenantId, string action, string entityType, string entityId, string performedBy, Dictionary<string, string>? details) =>
                {
                    lock (Audits)
                        Audits.Add(new AuditCall(tenantId, action, entityType, entityId, performedBy, details));
                    return true;
                });

            var ops = TestNotifications.CapturingOpsEvents(Events);
            var bindings = new AdminIdentityBindingService(Mock.Of<IAdminRepository>(), Cache, NullLogger<AdminIdentityBindingService>.Instance);
            var streams = new LiveStreamRevoker(SignalR, bindings, NullLogger<LiveStreamRevoker>.Instance);
            var slots = new DelegatedSlotService(Mock.Of<IAdminRepository>(), Mock.Of<IConfigRepository>(), Mock.Of<IDelegationInvitationRepository>(),
                Cache, NullLogger<DelegatedSlotService>.Instance, Clock);
            var pin = new MemberObjectIdPin(_configuration, new Lazy<OpsEventService>(() => ops), Cache, NullLogger<MemberObjectIdPin>.Instance);

            return new PrincipalRenameService(_configuration, store ?? Fixture.Store, admins.Object, push.Object, audit.Object, ops, streams, slots,
                pin, Cache, NullLogger<PrincipalRenameService>.Instance, Clock);
        }

        private static PushDevice Copy(PushDevice d) => new()
        {
            Scope = d.Scope, DeviceId = d.DeviceId, OwnerUpn = d.OwnerUpn, OwnerObjectId = d.OwnerObjectId, OwnerHomeTenantId = d.OwnerHomeTenantId,
        };

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }
}
