using System.Text.Json;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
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

    /// <summary>The account under <paramref name="upn"/>, its token issued five minutes before the service's clock reads <see cref="Start"/>.</summary>
    private static AdminIdentity Caller(string upn = N) => CallerIssued(FreshToken, upn);

    /// <summary>The account under <paramref name="upn"/> with a token issued at <paramref name="issuedAtUtc"/> (none: null).</summary>
    private static AdminIdentity CallerIssued(DateTime? issuedAtUtc, string upn = N) => new(upn, Tid, Oid) { Token = TokenIdentity.Member(issuedAtUtc) };

    /// <summary>The account under the new name with a token that does not show a member of its tenant (a guest, another identity provider).</summary>
    private static AdminIdentity ExternalCallerIssued(DateTime issuedAtUtc) => new(N, Tid, Oid) { Token = TokenIdentity.External(issuedAtUtc) };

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

    /// <summary>Seeds the row and the evidence that <paramref name="objectId"/> holds it in the version stored (D-458).</summary>
    private static async Task SeedHeldAsync(Harness h, RenameTable table, TableEntity row, string objectId = Oid)
    {
        await h.Fixture.SeedAsync(table, row);
        await h.Fixture.HoldAsync(table, row.PartitionKey, row.RowKey, Tid, objectId);
    }

    /// <summary>Every row an account with a binding can hold, each with the account's evidence.</summary>
    private static async Task SeedAccountAsync(Harness h, string upn = A)
    {
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(upn, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(upn, Constants.GlobalRoles.GlobalReader));
        await SeedHeldAsync(h, RenameTable.McpUsers, McpUser(upn, "unlimited", enabled: false));
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, upn, Oid, Constants.TenantRoles.Operator));
        await SeedHeldAsync(h, RenameTable.DelegatedAdmins, Delegation(upn, ManagedTid));
        await SeedHeldAsync(h, RenameTable.TenantGroupAssignments, Assignment(upn, Group, enabled: false));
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

        var outcome = await h.Service().FollowAsync(Caller());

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

        // The copies are the account's own in exactly the version the move wrote, so a later rename carries them on (D-458).
        foreach (var (table, pk, rk) in AccountRows(N).Where(r => r.Table != RenameTable.IdentityBindings))
            Assert.True(await h.Fixture.IsHeldAsync(table, pk, rk, Tid, Oid), $"{table} copy carries no evidence");
    }

    [Fact]
    public async Task A_move_is_audited_in_every_affected_tenant_and_reported_once()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedAccountAsync(h);
        h.GroupTenants[Group] = new List<string> { GroupTid1, GroupTid2 };

        await h.Service().FollowAsync(Caller());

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

        await Assert.ThrowsAsync<IOException>(() => h.Service().FollowAsync(Caller()));

        Assert.All(keys, key => Assert.False(h.Cache.TryGetValue(key, out _), key));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_member_anchor_moves_the_member_row_and_nothing_cross_tenant(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        // The binding was never used, so it is no anchor: nothing proves the Global Admin row is this account's.
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, ""));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, A, Oid));

        var outcome = await h.Service().FollowAsync(Caller());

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

        Assert.Empty((await h.Service().FollowAsync(Caller())).Aliases);
        Assert.Empty((await h.Service().FollowAsync(new AdminIdentity("app:client-2", Tid, Oid) { Token = TokenIdentity.Member(FreshToken) })).Aliases);
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Several_previous_upns_move_one_after_the_other(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A));
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, Older, Oid));

        var outcome = await h.Service().FollowAsync(Caller());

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

        var outcome = await h.Service().FollowAsync(Caller());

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

        await h.Service().FollowAsync(Caller());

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
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, A, Oid));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, OtherOid, Constants.TenantRoles.Operator));

        var outcome = await h.Service().FollowAsync(Caller());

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

            var outcome = await h.Service().FollowAsync(Caller());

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
        await SeedHeldAsync(h, RenameTable.McpUsers, McpUser(A, "pro"));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(N));

        var outcome = await h.Service().FollowAsync(Caller());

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
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, OtherTid, OtherOid));
        var service = h.Service();

        await service.FollowAsync(Caller());
        await service.FollowAsync(Caller());

        Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
    }

    // ── A binding follows a name change only inside one tenant ───────────────

    /// <summary>A name whose domain Microsoft Entra assigns to another tenant than the account's.</summary>
    private const string Elsewhere = "adm.person@elsewhere.example";

    /// <summary>A name whose domain Microsoft Entra knows no tenant for.</summary>
    private const string Nowhere = "adm.person@nowhere.example";

    private static readonly string[] CrossTenantRows = { "GlobalAdmins", "McpUsers", $"DelegatedAdmins:{ManagedTid}", $"TenantGroupAssignments:{Group}" };

    private static string NameCheckKey(string previousUpn, string upn) => $"principal-rename-names:{Tid}:{Oid}:{previousUpn}:{upn}";

    [Fact]
    public async Task Entra_is_asked_about_the_previous_and_the_new_name_before_a_binding_moves()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedAccountAsync(h);

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.Equal(new[] { N, A }, h.Entra.Asked);
    }

    [Fact]
    public async Task Two_names_in_one_domain_are_one_question()
    {
        const string renamed = "adm.renamed@old.example";
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedAccountAsync(h);

        var outcome = await h.Service().FollowAsync(Caller(renamed));

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.Equal(new[] { renamed }, h.Entra.Asked);
    }

    [Fact]
    public async Task A_member_row_without_a_binding_moves_without_asking_Entra()
    {
        // The member row is the tenant's own: no name of another tenant can gain anything through it.
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, Nowhere, Oid));

        var outcome = await h.Service().FollowAsync(Caller(Elsewhere));

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, Elsewhere));
        Assert.Empty(h.Entra.Asked);
    }

    [Theory]
    [InlineData(A, Elsewhere, "TargetNameInOtherTenant")]
    [InlineData(Elsewhere, N, "PreviousNameInOtherTenant")]
    public async Task A_name_of_another_tenant_refuses_the_move_without_writing(string previousUpn, string upn, string reason)
    {
        // The new name: an account whose sign-in name belongs to another organization. The previous name: an account an
        // operator bound in full outside the tenant of its name, which its tenant then renamed into a name of its own.
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        h.Entra.Owns("elsewhere.example", OtherTid);
        await SeedAccountAsync(h, previousUpn);

        var outcome = await h.Service().FollowAsync(Caller(upn));

        var alias = Assert.Single(outcome.Aliases);
        Assert.Equal((RenameStatus.Refused, reason), (alias.Status, alias.Reason));
        Assert.Empty(h.Fixture.Store.Writes);
        foreach (var (table, pk, rk) in AccountRows(previousUpn))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        var refused = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        Assert.Equal(OpsEventSeverity.Critical, refused.Severity);
        var details = Json(refused);
        Assert.Equal(reason, details.GetProperty("reason").GetString());
        Assert.Equal(Elsewhere, details.GetProperty("details").GetProperty("name").GetString());
        Assert.Equal(OtherTid, details.GetProperty("details").GetProperty("entraTenantId").GetString());
    }

    [Fact]
    public async Task A_name_of_another_tenant_refuses_even_while_the_other_name_gets_no_answer()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        h.Entra.Owns("elsewhere.example", OtherTid).Unanswered("old.example");
        await SeedAccountAsync(h);

        var outcome = await h.Service().FollowAsync(Caller(Elsewhere));

        Assert.Equal((RenameStatus.Refused, "TargetNameInOtherTenant"), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory]
    [InlineData(A, Nowhere)]
    [InlineData(Nowhere, N)]
    public async Task A_name_Entra_knows_no_tenant_for_leaves_the_cross_tenant_rows_for_an_operator(string previousUpn, string upn)
    {
        // A domain taken out of the tenant, or one Microsoft does not resolve yet: nothing says the name is the tenant's,
        // so the binding stays where it is. The member row is the tenant's own and follows.
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedAccountAsync(h, previousUpn);

        var outcome = await h.Service().FollowAsync(Caller(upn));

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        foreach (var (table, pk, rk) in AccountRows(previousUpn).Where(row => row.Table != RenameTable.TenantAdmins))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        foreach (var (table, pk, rk) in AccountRows(upn).Where(row => row.Table != RenameTable.TenantAdmins))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, previousUpn));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, upn));

        Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        var report = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, report.Severity);
        var summary = Json(report).GetProperty("summary");
        Assert.Equal(CrossTenantRows, Strings(summary.GetProperty("heldBack")));
        Assert.Equal(new[] { Nowhere }, Strings(summary.GetProperty("withoutTenant")));
        Assert.Equal(new[] { "TenantAdmins" }, Strings(summary.GetProperty("moved")));
    }

    [Fact]
    public async Task Rows_left_without_a_tenant_for_the_name_are_reported_once_a_day_and_never_as_critical()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(Nowhere, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(Nowhere));
        var service = h.Service();

        var first = await service.FollowAsync(Caller());
        var second = await service.FollowAsync(CallerIssued(FreshToken.AddMinutes(1)));

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(first.Aliases).Status);
        Assert.Equal(RenameStatus.HeldBack, Assert.Single(second.Aliases).Status);
        Assert.Empty(h.Fixture.Store.Writes);
        var report = Assert.Single(h.Events);
        Assert.Equal((OpsEventTypes.PrincipalRenamed, OpsEventSeverity.Warning), (report.EventType, report.Severity));
        Assert.Equal(
            $"UPN change detected, nothing followed: Microsoft Entra knows no tenant for {Nowhere}; the rows under {Nowhere} stay for an operator ({N})",
            report.Message);
        Assert.Equal(TimeSpan.FromDays(1), PrincipalRenameService.HeldReportWindow);
    }

    [Fact]
    public async Task Rows_held_back_for_lack_of_evidence_keep_their_own_reason()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.Equal(
            $"UPN change detected, nothing followed: the rows under {A} were granted or changed after the account last held them; they stay for an operator ({N})",
            Assert.Single(h.Events).Message);
        // Nothing would move, so nothing was asked.
        Assert.Empty(h.Entra.Asked);
    }

    [Theory]
    [InlineData("new.example")]
    [InlineData("old.example")]
    public async Task Without_an_answer_from_Entra_the_move_fails_writes_nothing_and_asks_again_only_after_a_minute(string unanswered)
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        h.Entra.Unanswered(unanswered);
        await SeedAccountAsync(h);
        var service = h.Service();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.FollowAsync(Caller()));
        // Entra answers again, but the account's next token comes within the minute.
        h.Entra.Owns(unanswered, Tid);
        var asked = h.Entra.Asked.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.FollowAsync(CallerIssued(FreshToken.AddMinutes(1))));

        Assert.Equal(asked, h.Entra.Asked.Count);
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.Empty(h.Events);
        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        var remembered = Assert.Single(h.Cache.Entries, e => NameCheckKey(A, N).Equals(e.Key));
        Assert.Equal(PrincipalRenameService.NameCheckFailureWindow, remembered.AbsoluteExpirationRelativeToNow);
        Assert.Equal(TimeSpan.FromMinutes(1), PrincipalRenameService.NameCheckFailureWindow);
    }

    [Fact]
    public async Task What_Entra_said_is_remembered_per_account_and_name_pair_whatever_the_token()
    {
        // The move runs before the rate limit and looks again with every new token: the token must not decide how
        // often Entra is asked.
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(Nowhere, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(Nowhere));
        var service = h.Service();

        await service.FollowAsync(Caller());
        await service.FollowAsync(CallerIssued(FreshToken.AddMinutes(1)));
        await service.FollowAsync(CallerIssued(FreshToken.AddMinutes(2)));

        Assert.Equal(new[] { N, Nowhere }, h.Entra.Asked);
        var remembered = Assert.Single(h.Cache.Entries, e => NameCheckKey(Nowhere, N).Equals(e.Key));
        Assert.Equal(PrincipalRenameService.NameCheckWindow, remembered.AbsoluteExpirationRelativeToNow);
        Assert.Equal(TimeSpan.FromMinutes(5), PrincipalRenameService.NameCheckWindow);

        // Another name of the same account is another question.
        await service.FollowAsync(Caller("adm.renamed@new.example"));
        Assert.Equal(4, h.Entra.Asked.Count);
    }

    [Fact]
    public async Task A_dry_run_reports_a_name_of_another_tenant_as_the_refusal_it_would_be()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "DryRun");
        h.Entra.Owns("elsewhere.example", OtherTid);
        await SeedAccountAsync(h);

        var outcome = await h.Service().FollowAsync(Caller(Elsewhere));

        Assert.Equal((RenameStatus.Refused, "TargetNameInOtherTenant"), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        var report = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, report.Severity);
        Assert.Equal("TargetNameInOtherTenant", Json(report).GetProperty("summary").GetProperty("wouldRefuse").GetString());
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Fact]
    public async Task A_dry_run_reports_the_rows_a_name_without_a_tenant_would_leave_behind()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "DryRun");
        await SeedAccountAsync(h);

        var outcome = await h.Service().FollowAsync(Caller(Nowhere));

        Assert.Equal(RenameStatus.DryRun, Assert.Single(outcome.Aliases).Status);
        Assert.Empty(h.Fixture.Store.Writes);
        var summary = Json(Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed)).GetProperty("summary");
        Assert.Equal(new[] { "TenantAdmins" }, Strings(summary.GetProperty("wouldMove")));
        Assert.Equal(CrossTenantRows, Strings(summary.GetProperty("heldBack")));
        Assert.Equal(new[] { Nowhere }, Strings(summary.GetProperty("withoutTenant")));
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

            await h.Service().FollowAsync(Caller());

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

            await h.Service().FollowAsync(Caller());

            var (_, npk, nrk) = AccountRows(N).Single(r => r.Table == target);
            Assert.False((await h.Fixture.GetAsync(target, npk, nrk))!.GetBoolean("IsEnabled"));
            Assert.Null(await h.Fixture.GetAsync(target, pk, rk));
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_member_row_added_again_in_the_window_stays_with_its_new_owner(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, A, Oid));
        var readded = false;
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (!readded && w.Table == RenameTable.TenantAdmins)
            {
                readded = true;
                await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, objectId: null)); // re-added: pin reset
            }
        };

        await h.Service().FollowAsync(Caller());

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
            Task.Run(() => h.Service().FollowAsync(Caller())),
            Task.Run(() => h.Service().FollowAsync(Caller())));

        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
        foreach (var (table, pk, rk) in AccountRows(N))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        Assert.Equal(new[] { "AdminIdentityBinding", "DelegatedAdmin", "DelegatedGroupAccess", "TenantAdmin" },
            h.Audits.Select(a => a.EntityType).OrderBy(t => t, StringComparer.Ordinal));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_run_whose_rows_another_run_moved_still_reports_the_binding_it_deletes(string store)
    {
        // One interleaving of the two runs above, pinned: the first run creates the new binding and pauses; the second
        // claims it, moves every row and pauses right before deleting the previous binding; the first finds its rows gone
        // and deletes the previous binding itself. Nothing is taken back (the second run's claim changed the new binding),
        // and the binding is audited once, by the run that deleted the previous one.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        h.GroupTenants[Group] = new List<string> { GroupTid1 };
        var first = new InterceptingRenameStore(h.Fixture.Store);
        var second = new InterceptingRenameStore(h.Fixture.Store);
        var firstPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGoes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGoes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeWrite = async w =>
        {
            if (w.Operation == "Move" && firstPaused.TrySetResult())
                await firstGoes.Task;
        };
        second.BeforeWrite = async w =>
        {
            if (w.Operation == "Delete" && w.Table == RenameTable.IdentityBindings && w.RowKey == A && secondPaused.TrySetResult())
                await secondGoes.Task;
        };

        var firstRun = Task.Run(() => h.Service(first).FollowAsync(Caller()));
        await firstPaused.Task;
        var secondRun = Task.Run(() => h.Service(second).FollowAsync(Caller()));
        await secondPaused.Task;
        firstGoes.SetResult();
        await firstRun;
        secondGoes.SetResult();
        await secondRun;

        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
        foreach (var (table, pk, rk) in AccountRows(N))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        Assert.Equal(new[] { "AdminIdentityBinding", "DelegatedAdmin", "DelegatedGroupAccess", "TenantAdmin" },
            h.Audits.Select(a => a.EntityType).OrderBy(t => t, StringComparer.Ordinal));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_run_that_finds_the_rows_moved_completes_the_move_and_audits_the_binding_once(string store)
    {
        // The other interleaving of the two runs above, pinned (CI 2026-12-03): the first run moves every row and pauses
        // right before deleting the previous binding; the second runs completely meanwhile. It finds the previous binding
        // without rows and deletes it, and since the new UPN's binding names it as moved from there, that delete completes
        // the move: the second run audits the binding, the first one's delete then fails and audits nothing.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        h.GroupTenants[Group] = new List<string> { GroupTid1 };
        var first = new InterceptingRenameStore(h.Fixture.Store);
        var firstPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGoes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeWrite = async w =>
        {
            if (w.Operation == "Delete" && w.Table == RenameTable.IdentityBindings && w.RowKey == A && firstPaused.TrySetResult())
                await firstGoes.Task;
        };

        var firstRun = Task.Run(() => h.Service(first).FollowAsync(Caller()));
        await firstPaused.Task;
        var second = await h.Service().FollowAsync(Caller());
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.Single(h.Audits, a => a.EntityType == "AdminIdentityBinding"); // by the second run, the first one still waits
        firstGoes.SetResult();
        await firstRun;

        Assert.Equal(RenameStatus.NothingToMove, Assert.Single(second.Aliases).Status);
        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.Null(await h.Fixture.GetAsync(table, pk, rk));
        foreach (var (table, pk, rk) in AccountRows(N))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        Assert.Equal(new[] { "AdminIdentityBinding", "DelegatedAdmin", "DelegatedGroupAccess", "TenantAdmin" },
            h.Audits.Select(a => a.EntityType).OrderBy(t => t, StringComparer.Ordinal));
        Assert.Equal("Moved", h.Audits.Single(a => a.EntityType == "AdminIdentityBinding").Details!["Result"]);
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
            await clean.Service(counting).FollowAsync(Caller());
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

            var secondRun = Task.Run(() => h.Service(second).FollowAsync(Caller()));
            await Task.WhenAny(paused.Task, secondRun);
            await h.Service().FollowAsync(Caller());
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

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service().FollowAsync(Caller()));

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
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A));
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (w.Operation == "Delete" && w.Table == RenameTable.IdentityBindings)
                await h.Fixture.ChangeAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A, "ObjectId", OtherOid);
        };

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal((RenameStatus.Refused, "BindingChangedDuringMove"), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.Contains(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused && e.Severity == OpsEventSeverity.Critical);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_grant_to_the_previous_name_during_the_move_keeps_the_binding_its_row_needs(string store)
    {
        // An operator grants to the previous name while the move runs: the grant writes its row and stamps the binding,
        // so the move's delete of that binding fails. No alarm; the binding stays for the new row, which is not the
        // account's and is held back on the next run (D-458).
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A));
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (w.Operation == "Delete" && w.Table == RenameTable.IdentityBindings)
            {
                h.Fixture.Store.BeforeWrite = null;
                await h.Fixture.SeedAsync(RenameTable.McpUsers, McpUser(A, "pro"));
                await h.Fixture.ChangeAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A, "LastGrantedAt", DateTimeOffset.UtcNow);
            }
        };

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.Incomplete, Assert.Single(outcome.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);

        var next = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(next.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_run_that_dies_after_any_write_is_completed_by_the_next_one(string store)
    {
        int writes;
        await using (var clean = await Harness.CreateAsync(store))
        {
            await SeedAccountAsync(clean);
            await clean.Service().FollowAsync(Caller());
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
            await Assert.ThrowsAnyAsync<Exception>(() => h.Service().FollowAsync(Caller()));

            h.Fixture.Store.BeforeWrite = null;
            await h.Service().FollowAsync(Caller());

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

    // ── Evidence: only what the account itself held moves (D-458) ────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_role_granted_to_the_previous_name_after_the_account_left_it_stays_there(string store)
    {
        // The finding: the account held the previous name and left it; the name went to someone else, and an operator
        // then granted Global Admin to it. The account's own rows move; the new grant stays with the name, and so does
        // the binding guarding it, so neither the account nor anybody else gets it through the move.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.McpUsers, McpUser(A, "pro"));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, A));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        var renamed = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, renamed.Severity);
        Assert.Equal(new[] { "GlobalAdmins" }, Strings(Json(renamed).GetProperty("summary").GetProperty("heldBack")));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task An_old_token_under_the_previous_name_never_confirms_a_role_granted_after_the_rename(string store)
    {
        // The account still holds a token naming the previous UPN, issued before the grant, and calls with it: that
        // proves nothing about the grant. Its next token under the new name finds the grant without evidence.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        var granted = (await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A))!.Timestamp!.Value.UtcDateTime;

        await h.Service().FollowAsync(CallerIssued(granted.AddMinutes(-10), A));
        Assert.Empty(h.Fixture.Store.Writes);

        var outcome = await h.Service().FollowAsync(CallerIssued(granted.AddHours(3)));

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task When_nothing_under_the_previous_name_was_the_accounts_the_run_writes_nothing(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.DelegatedAdmins, Delegation(A, ManagedTid));
        await h.Fixture.SeedAsync(RenameTable.TenantGroupAssignments, Assignment(A, Constants.TenantGroupIds.ForHomeTenant(Tid)));
        var service = h.Service();

        var outcome = await service.FollowAsync(Caller());
        await service.FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N));
        // Reported once a day, however often the account comes back.
        var report = Assert.Single(h.Events);
        Assert.Equal(OpsEventTypes.PrincipalRenamed, report.EventType);
        Assert.Equal(OpsEventSeverity.Warning, report.Severity);
        Assert.Equal(
            new[] { "GlobalAdmins", $"DelegatedAdmins:{ManagedTid}", $"TenantGroupAssignments:{Constants.TenantGroupIds.ForHomeTenant(Tid)}" },
            Strings(Json(report).GetProperty("summary").GetProperty("heldBack")));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_member_row_widened_or_disabled_and_enabled_again_after_the_account_left_stays_there(string store)
    {
        // A tenant admin edits the entry of the name, meaning its new holder: a higher role, or the entry disabled and
        // enabled again. The second leaves the content exactly as the account held it; the version is new (D-458).
        foreach (var edits in new[]
                 {
                     new (string Column, object Value)[] { ("Role", Constants.TenantRoles.Admin) },
                     new (string Column, object Value)[] { ("IsEnabled", false), ("IsEnabled", true) },
                 })
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, A, Oid, Constants.TenantRoles.Viewer));
            foreach (var (column, value) in edits)
                await h.Fixture.ChangeAsync(RenameTable.TenantAdmins, Tid, A, column, value);

            var outcome = await h.Service().FollowAsync(Caller());

            Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
            Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
            var (lastColumn, lastValue) = edits[^1];
            Assert.Equal(lastValue, (await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, A))![lastColumn]);
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_hand_edit_that_promotes_a_held_row_voids_its_evidence(string store)
    {
        // A Global Reader row is made by hand; editing it to Global Admin by hand changes its content, so the evidence the
        // account recorded for the reader row no longer covers it.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A, Constants.GlobalRoles.GlobalReader));
        await h.Fixture.ChangeAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A, "Role", Constants.GlobalRoles.GlobalAdmin);

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_disabled_row_moves_without_evidence_so_a_lock_follows_the_account(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.McpUsers, McpUser(A, "pro", enabled: false));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid, enabled: false));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.False((await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N))!.GetBoolean("IsEnabled"));
        Assert.False((await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N))!.GetBoolean("IsEnabled"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Rows_last_written_before_the_rule_move_without_evidence_and_are_named(string store)
    {
        await using var h = await Harness.CreateAsync(store, evidenceRequiredSince: DateTimeOffset.UtcNow.AddDays(1));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
        var renamed = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(new[] { "GlobalAdmins", "TenantAdmins" }, Strings(Json(renamed).GetProperty("summary").GetProperty("predatesEvidence")));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_row_changed_while_it_moves_is_held_back_unless_the_change_disables_it(string store)
    {
        foreach (var (target, column, value) in new (RenameTable, string, object)[]
                 {
                     (RenameTable.GlobalAdmins, "Role", Constants.GlobalRoles.GlobalAdmin),
                     (RenameTable.TenantAdmins, "Role", Constants.TenantRoles.Admin),
                     (RenameTable.DelegatedAdmins, "Role", Constants.DelegatedRoles.DelegatedReader),
                 })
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
                    await h.Fixture.ChangeAsync(target, pk, rk, column, value);
                }
            };

            var outcome = await h.Service().FollowAsync(Caller());

            Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
            var (_, npk, nrk) = AccountRows(N).Single(r => r.Table == target);
            Assert.Null(await h.Fixture.GetAsync(target, npk, nrk));
            Assert.Equal(value, (await h.Fixture.GetAsync(target, pk, rk))![column]);
        }
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_held_row_is_never_deleted_by_the_row_the_new_name_already_has(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.McpUsers, McpUser(A, "pro"));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(N, Constants.GlobalRoles.GlobalReader));

        await h.Service().FollowAsync(Caller());

        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, (await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A))!.GetString("Role"));
        Assert.Equal(Constants.GlobalRoles.GlobalReader, (await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N))!.GetString("Role"));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_binding_without_rows_is_released_not_moved(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.NothingToMove, Assert.Single(outcome.Aliases).Status);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N));
        Assert.Empty(h.Events);
        Assert.Empty(h.Audits);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task The_previous_binding_left_by_a_move_that_died_is_deleted_and_audited_as_moved(string store)
    {
        // The move died between its rows and its last step and had created the new binding as a copy of the previous one.
        var binding = await CompleteMoveLeftWithAsync(store, RenameRows.Copy(
            Binding(A, Tid, Oid), AdminIdentityBindingEntity.Partition, N, N, renamedFrom: A, renamedAt: Earlier));

        Assert.Equal("Moved", binding.Details!["Result"]);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task The_previous_binding_left_by_a_move_into_an_own_binding_is_audited_as_merged(string store)
    {
        // The same, but the move had claimed a binding the new UPN already had: it keeps its own BoundDate.
        var own = Binding(N, Tid, Oid);
        own[RenameRows.BoundDate] = Earlier.AddDays(-30);
        own[RenameRows.RenamedFrom] = A;
        own[RenameRows.RenamedAt] = Earlier;

        var binding = await CompleteMoveLeftWithAsync(store, own);

        Assert.Equal("MergedIntoExisting", binding.Details!["Result"]);
    }

    /// <summary>
    /// Seeds what a move that died before its last step leaves (the previous binding without rows, the new UPN's binding
    /// renamed from it) and runs the account once more: the run completes the move and audits the binding once.
    /// </summary>
    private static async Task<AuditCall> CompleteMoveLeftWithAsync(string store, TableEntity bindingN)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, bindingN);

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.NothingToMove, Assert.Single(outcome.Aliases).Status);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N));
        var audit = Assert.Single(h.Audits);
        Assert.Equal(("UPDATE", "AdminIdentityBinding", N), (audit.Action, audit.EntityType, audit.EntityId));
        return audit;
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_write_whose_version_does_not_come_back_moves_the_row_without_evidence(string store)
    {
        // The store clears the ETag when the service reports none: the move lands, and the copies wait for the account's
        // next token instead of carrying evidence for a version nobody knows.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        h.Fixture.Store.AfterWrite = RenameRows.ForgetVersion;

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        foreach (var (table, pk, rk) in AccountRows(N))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        foreach (var (table, pk, rk) in AccountRows(N).Where(r => r.Table != RenameTable.IdentityBindings))
            Assert.False(await h.Fixture.IsHeldAsync(table, pk, rk, Tid, Oid), $"{table} copy carries evidence for an unknown version");
        Assert.DoesNotContain(h.Fixture.Store.Writes, w => w.Operation == "RecordEvidence");
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Rows_held_back_on_a_second_look_are_reported_and_leave_no_binding_behind(string store)
    {
        // The only row is changed while it moves: it stays, nothing moved, and the binding the run created for it under
        // the new name is taken back; an operator still hears about the held row.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A, Constants.GlobalRoles.GlobalReader));
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (w.Table == RenameTable.GlobalAdmins)
            {
                h.Fixture.Store.BeforeWrite = null;
                await h.Fixture.ChangeAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A, "Role", Constants.GlobalRoles.GlobalAdmin);
            }
        };

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.Null(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        var report = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, report.Severity);
        Assert.Equal(new[] { "GlobalAdmins" }, Strings(Json(report).GetProperty("summary").GetProperty("heldBack")));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_row_that_moves_only_because_it_predates_the_evidence_makes_the_report_a_warning(string store)
    {
        await using var h = await Harness.CreateAsync(store, evidenceRequiredSince: DateTimeOffset.UtcNow.AddDays(1));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, A, Oid, Constants.TenantRoles.Viewer));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
        Assert.Equal(OpsEventSeverity.Warning, Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed).Severity);
    }

    [Theory, AzuriteStore]
    public async Task A_role_disabled_and_enabled_again_by_the_real_writers_after_the_rename_stays_with_the_name(string store)
    {
        // The review's sequence through the production writers on storage: the account holds a delegation and an MCP seat
        // and proves it with its own sign-in; an operator disables the delegation, the account is renamed, the operator
        // enables the delegation again for the name's next holder. Its content is exactly what the account held, its
        // version is not: only the seat moves (D-458).
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[]
        {
            Constants.TableNames.AdminIdentityBindings, Constants.TableNames.GlobalAdmins, Constants.TableNames.McpUsers,
            Constants.TableNames.TenantAdmins, Constants.TableNames.DelegatedAdmins, Constants.TableNames.TenantGroups,
            Constants.TableNames.TenantGroupAssignments,
        });
        var repo = new TableAdminRepository(name => tables[name], NullLogger<TableAdminRepository>.Instance);
        var renames = new TablePrincipalRenameStore(table => tables[TablePrincipalRenameStore.TableName(table)]);
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        var service = h.Service(renames);
        Assert.True(await repo.TryAddIdentityBindingAsync(A, Tid, Oid, "operator@ops.example"));
        await repo.UpsertDelegatedAdminAsync(A, ManagedTid, Constants.DelegatedRoles.DelegatedAdmin, Constants.DelegatedStatus.Active,
            "manual", "operator@ops.example");
        await repo.AddMcpUserAsync(A, "operator@ops.example");
        // The production writers stamp the binding with the real clock; the service records the evidence after it.
        h.Clock.SetUtcNow(DateTimeOffset.UtcNow);
        await service.FollowAsync(CallerIssued(DateTime.UtcNow.AddHours(2), A));
        Assert.Equal(2, (await renames.FindEvidenceAsync(Tid, Oid)).Count);

        Assert.True(await repo.SetDelegatedAdminEnabledAsync(A, ManagedTid, false));
        Assert.True(await repo.SetDelegatedAdminEnabledAsync(A, ManagedTid, true));
        var outcome = await service.FollowAsync(CallerIssued(DateTime.UtcNow.AddHours(3)));

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.True((await renames.GetAsync(RenameTable.DelegatedAdmins, A, ManagedTid))!.GetBoolean("IsEnabled"));
        Assert.Null(await renames.GetAsync(RenameTable.DelegatedAdmins, N, ManagedTid));
        Assert.NotNull(await renames.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, N));
        Assert.Equal(Oid, (await repo.GetIdentityBindingAsync(A))!.ObjectId);
        Assert.Equal(new[] { $"DelegatedAdmins:{ManagedTid}" },
            Strings(Json(Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed)).GetProperty("summary").GetProperty("heldBack")));
    }

    // ── A rebind or a grant after the token (D-462) ──────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_token_older_than_the_new_names_unpinned_binding_moves_nothing_until_a_newer_one_comes(string store)
    {
        // The operator granted the new name without an object id after the token was issued. Claiming that binding is a
        // first sign-in, so the move waits for the account's next token: nothing written, nothing reported.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));
        var granted = (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.Timestamp!.Value.UtcDateTime;

        var waiting = await h.Service().FollowAsync(CallerIssued(granted.AddMinutes(-7)));

        Assert.Equal(RenameStatus.AwaitsFreshToken, Assert.Single(waiting.Aliases).Status);
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.Empty(h.Events);
        Assert.Equal("", (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));

        // Fetched right after the grant: Entra dates iat five minutes back.
        var moved = await h.Service().FollowAsync(CallerIssued(granted.AddMinutes(-5)));

        Assert.Equal(RenameStatus.Moved, Assert.Single(moved.Aliases).Status);
        Assert.Equal(Oid, (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
    }

    [Fact]
    public async Task A_dry_run_with_a_token_older_than_the_new_names_unpinned_binding_reports_no_move()
    {
        // The move would wait for the account's next token, so a dry run reports no move that On would not make.
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "DryRun");
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));
        var granted = (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.Timestamp!.Value.UtcDateTime;

        var outcome = await h.Service().FollowAsync(CallerIssued(granted.AddMinutes(-7)));

        Assert.Equal(RenameStatus.AwaitsFreshToken, Assert.Single(outcome.Aliases).Status);
        Assert.Empty(h.Events);
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_grant_of_the_new_name_during_the_move_waits_for_a_token_issued_after_it(string store)
    {
        // The new name had no binding when the move looked; an operator grants it without an object id just before the
        // move creates one. The claim reads the grant's binding and judges the token against it: nothing moves.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (w.Table == RenameTable.IdentityBindings && w.RowKey == N)
            {
                h.Fixture.Store.BeforeWrite = null;
                await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));
            }
        };

        var outcome = await h.Service().FollowAsync(CallerIssued(DateTime.UtcNow.AddMinutes(-10)));

        Assert.Equal(RenameStatus.AwaitsFreshToken, Assert.Single(outcome.Aliases).Status);
        Assert.Equal("", (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.Empty(h.Events);
    }

    // ── The first pin under the new name is for a member of the tenant ───────

    private const string ExternalClaimRefused = "TargetUnpinnedForExternalIdentity";

    [Theory, MemoryStore, AzuriteStore]
    public async Task An_account_its_token_does_not_show_as_a_member_never_claims_the_new_names_unpinned_binding(string store)
    {
        // An operator granted the new name without an object id, so its binding waits for the member the name belongs
        // to. The account moving onto the name holds its own roles, but claiming that binding is a first sign-in under
        // the name, and its token does not show a member: it would take whatever was granted to the name.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));
        var afterTheGrant = (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.Timestamp!.Value.UtcDateTime.AddMinutes(1);

        var outcome = await h.Service().FollowAsync(ExternalCallerIssued(afterTheGrant));

        var alias = Assert.Single(outcome.Aliases);
        Assert.Equal((RenameStatus.Refused, ExternalClaimRefused), (alias.Status, alias.Reason));
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.Equal("", (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));
        foreach (var (table, pk, rk) in AccountRows(A))
            Assert.NotNull(await h.Fixture.GetAsync(table, pk, rk));
        var refused = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        Assert.Equal(OpsEventSeverity.Critical, refused.Severity);
        // The event names the sign in the token that decided, as the Warning of a refused first pin does.
        Assert.Equal(TokenIdentity.GuestFlag, Json(refused).GetProperty("details").GetProperty("externalSignal").GetString());

        // The token is all that stood in the way: with one that shows a member, the same move goes through.
        var moved = await h.Service().FollowAsync(CallerIssued(afterTheGrant));

        Assert.Equal(RenameStatus.Moved, Assert.Single(moved.Aliases).Status);
        Assert.Equal(Oid, (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_grant_of_the_new_name_during_the_move_is_never_claimed_by_an_external_account(string store)
    {
        // The new name had no binding when the move looked, so the account's own binding would have followed it. An
        // operator grants the name without an object id just before that: the claim reads the grant's binding, and its
        // first pin is not this account's to take, however new its token is.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        h.Fixture.Store.BeforeWrite = async w =>
        {
            if (w.Table == RenameTable.IdentityBindings && w.RowKey == N)
            {
                h.Fixture.Store.BeforeWrite = null;
                await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));
            }
        };

        var outcome = await h.Service().FollowAsync(ExternalCallerIssued(DateTime.UtcNow.AddMinutes(10)));

        var alias = Assert.Single(outcome.Aliases);
        Assert.Equal((RenameStatus.Refused, ExternalClaimRefused), (alias.Status, alias.Reason));
        Assert.Equal("", (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        var refused = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        Assert.Equal(OpsEventSeverity.Critical, refused.Severity);
        Assert.Equal(TokenIdentity.GuestFlag, Json(refused).GetProperty("details").GetProperty("externalSignal").GetString());
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task An_external_account_still_moves_what_is_pinned_to_it(string store)
    {
        // Bound by an operator with its object id, it keeps its roles through a name change like any other account:
        // nothing gets pinned that was not pinned to it before.
        foreach (var ownBindingUnderTheNewName in new[] { false, true })
        {
            await using var h = await Harness.CreateAsync(store);
            await SeedAccountAsync(h);
            if (ownBindingUnderTheNewName)
                await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, Oid));

            var outcome = await h.Service().FollowAsync(ExternalCallerIssued(FreshToken));

            Assert.Equal(RenameStatus.Moved, Assert.Single(outcome.Aliases).Status);
            Assert.Equal(Oid, (await h.Fixture.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N))!.GetString("ObjectId"));
            Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
            Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        }
    }

    [Fact]
    public async Task A_dry_run_reports_the_claim_of_an_external_account_as_the_refusal_it_would_be()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "DryRun");
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));

        var outcome = await h.Service().FollowAsync(ExternalCallerIssued(DateTime.UtcNow.AddMinutes(10)));

        Assert.Equal((RenameStatus.Refused, ExternalClaimRefused), (outcome.Aliases[0].Status, outcome.Aliases[0].Reason));
        Assert.DoesNotContain(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenameRefused);
        var report = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(OpsEventSeverity.Warning, report.Severity);
        Assert.Equal(ExternalClaimRefused, Json(report).GetProperty("summary").GetProperty("wouldRefuse").GetString());
        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task After_a_rebind_what_the_account_held_before_it_proves_nothing(string store)
    {
        // The name changed hands, the operator rebound it, and the account that left it pinned it again with a token Entra
        // still issued under the old name. The rebind counts like a write of every row behind the binding: the account's
        // evidence from before it carries none of them. Its own member row is no row behind the binding and moves.
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        await h.Fixture.ChangeAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A, "BoundDate",
            DateTimeOffset.UtcNow.AddMinutes(1));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.DelegatedAdmins, A, ManagedTid));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.DelegatedAdmins, N, ManagedTid));
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
        var renamed = Assert.Single(h.Events, e => e.EventType == OpsEventTypes.PrincipalRenamed);
        Assert.Equal(new[] { "GlobalAdmins", $"DelegatedAdmins:{ManagedTid}" },
            Strings(Json(renamed).GetProperty("summary").GetProperty("heldBack")));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task After_a_rebind_rows_from_before_the_evidence_rule_no_longer_move_without_evidence(string store)
    {
        // The same rows move without evidence while their binding predates the rule too
        // (Rows_last_written_before_the_rule_move_without_evidence_and_are_named).
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(1);
        await using var h = await Harness.CreateAsync(store, evidenceRequiredSince: cutoff);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(A, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.ChangeAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, A, "BoundDate", cutoff.AddMinutes(1));

        var outcome = await h.Service().FollowAsync(Caller());

        Assert.Equal(RenameStatus.HeldBack, Assert.Single(outcome.Aliases).Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task After_a_rebind_only_a_token_issued_an_hour_after_it_records_evidence(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(N));
        var written = (await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N))!.Timestamp!.Value.UtcDateTime;
        var rebound = written.AddHours(1);
        await h.Fixture.ChangeAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, N, "BoundDate",
            new DateTimeOffset(rebound, TimeSpan.Zero));

        // An hour after the row's write is not enough when the binding was rebound after it.
        await h.Service().FollowAsync(CallerIssued(written.AddMinutes(61)));
        await h.Service().FollowAsync(CallerIssued(rebound.AddMinutes(59)));
        Assert.Empty(h.Fixture.Store.Writes);

        await h.Service().FollowAsync(CallerIssued(rebound.AddMinutes(61)));

        Assert.Single(h.Fixture.Store.Writes, w => w.Operation == "RecordEvidence");
    }

    // ── Recording the evidence ────────────────────────────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task The_account_records_evidence_only_with_a_token_issued_an_hour_after_the_row_was_written(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, Oid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(N));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, Oid));
        var written = new[]
        {
            (await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N))!.Timestamp!.Value,
            (await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N))!.Timestamp!.Value,
        }.Max().UtcDateTime;

        // A token from before the last write, or less than an hour after it, or without iat, proves nothing.
        await h.Service().FollowAsync(CallerIssued(written.AddMinutes(-5)));
        await h.Service().FollowAsync(CallerIssued(written.AddMinutes(59)));
        await h.Service().FollowAsync(CallerIssued(null));
        Assert.Empty(h.Fixture.Store.Writes);

        await h.Service().FollowAsync(CallerIssued(written.AddMinutes(61)));

        Assert.True(await h.Fixture.IsHeldAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N, Tid, Oid));
        Assert.True(await h.Fixture.IsHeldAsync(RenameTable.TenantAdmins, Tid, N, Tid, Oid));
        Assert.Equal(2, h.Fixture.Store.Writes.Count);

        // Recorded once: a second run finds the evidence and writes nothing.
        await h.Service().FollowAsync(CallerIssued(written.AddMinutes(90)));
        Assert.Equal(2, h.Fixture.Store.Writes.Count);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Only_the_account_the_current_name_is_anchored_to_records_evidence(string store)
    {
        // The name now belongs to someone else's anchors: presenting it proves nothing for this account.
        await using var h = await Harness.CreateAsync(store);
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, OtherOid));
        await h.Fixture.SeedAsync(RenameTable.GlobalAdmins, GlobalAdmin(N));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, OtherOid));

        await h.Service().FollowAsync(CallerIssued(DateTime.UtcNow.AddHours(2)));

        Assert.Empty(h.Fixture.Store.Writes);
    }

    [Theory]
    [InlineData("DryRun", null, true)]
    [InlineData(null, OtherTid, true)]
    [InlineData("Off", null, false)]
    public async Task Evidence_is_recorded_in_a_dry_run_and_outside_the_canary_list_but_not_when_off(string? mode, string? tenants, bool recorded)
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode, tenants);
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, Oid));

        await h.Service().FollowAsync(CallerIssued(DateTime.UtcNow.AddHours(2)));

        Assert.Equal(recorded, await h.Fixture.IsHeldAsync(RenameTable.TenantAdmins, Tid, N, Tid, Oid));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task The_upkeep_removes_evidence_whose_row_is_gone_or_written_since_and_keeps_the_rest(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(N));
        await SeedHeldAsync(h, RenameTable.McpUsers, McpUser(N, "pro"));
        await SeedHeldAsync(h, RenameTable.DelegatedAdmins, Delegation(N, ManagedTid));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Row(RenameEvidence.Partition, $"{Tid}|{Oid}|Unknown|x|y",
            ("RoleTable", "Unknown"), ("RolePartitionKey", "x"), ("RoleRowKey", "y"), ("RoleETag", "W/\"1\"")));
        await h.Fixture.ChangeAsync(RenameTable.McpUsers, McpUserEntity.Partition, N, "UsagePlan", "unlimited");
        await h.Fixture.RemoveAsync(RenameTable.DelegatedAdmins, N, ManagedTid);

        Assert.Equal(3, await h.Service().RemoveStaleEvidenceAsync());

        var left = Assert.Single(await h.Fixture.EvidenceAsync());
        Assert.Equal((RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N), RenameEvidence.RoleOf(left));
        Assert.True(await h.Fixture.IsHeldAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N, Tid, Oid));
        Assert.Equal(0, await h.Service().RemoveStaleEvidenceAsync());
    }

    [Fact]
    public async Task The_upkeep_writes_nothing_while_the_feature_is_off()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "Off");
        await SeedHeldAsync(h, RenameTable.McpUsers, McpUser(N, "pro"));
        await h.Fixture.RemoveAsync(RenameTable.McpUsers, McpUserEntity.Partition, N);

        Assert.Equal(0, await h.Service().RemoveStaleEvidenceAsync());
        Assert.Single(await h.Fixture.EvidenceAsync());
    }

    // ── The brake ────────────────────────────────────────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task An_old_token_never_moves_the_account_back(string store)
    {
        await using var h = await Harness.CreateAsync(store);
        await SeedAccountAsync(h);
        await h.Service().FollowAsync(Caller());

        // The old tab still sends a token from before the rename; one without iat is no better.
        Assert.Equal(RenameStatus.Braked, (await h.Service().FollowAsync(CallerIssued(Start.UtcDateTime.AddHours(-2), A))).Aliases.Single().Status);
        Assert.Equal(RenameStatus.Braked, (await h.Service().FollowAsync(CallerIssued(null, A))).Aliases.Single().Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, N));

        // A token issued an hour after the move under the previous name is a rename back.
        h.Clock.SetUtcNow(Start.AddHours(2));
        var back = await h.Service().FollowAsync(CallerIssued(Start.UtcDateTime.AddHours(1).AddMinutes(1), A));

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
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, A, Oid));
        await h.Fixture.SeedAsync(RenameTable.TenantAdmins, Member(Tid, N, Oid));
        await h.Service().FollowAsync(Caller());

        var back = await h.Service().FollowAsync(CallerIssued(Start.UtcDateTime.AddMinutes(-30), A));

        Assert.Equal(RenameStatus.Braked, back.Aliases.Single().Status);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, N));
        Assert.Null(await h.Fixture.GetAsync(RenameTable.TenantAdmins, Tid, A));
    }

    // ── Push devices ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Push_devices_of_the_account_name_the_new_upn()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory);
        await SeedHeldAsync(h, RenameTable.TenantAdmins, Member(Tid, A, Oid));
        h.Devices.AddRange(new[]
        {
            new PushDevice { Scope = Tid, DeviceId = "own-tenant", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = Tid },
            new PushDevice { Scope = Constants.Push.PlatformScope, DeviceId = "own-platform", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = Tid },
            new PushDevice { Scope = Tid, DeviceId = "other-account", OwnerUpn = A, OwnerObjectId = OtherOid, OwnerHomeTenantId = Tid },
            new PushDevice { Scope = Constants.Push.PlatformScope, DeviceId = "other-tenant", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = OtherTid },
        });

        await h.Service().FollowAsync(Caller());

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

        Assert.Empty((await h.Service().FollowAsync(Caller())).Aliases);
        Assert.Empty(h.Fixture.Store.Writes);
        Assert.NotNull(await h.Fixture.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, A));
    }

    [Fact]
    public async Task The_canary_list_lets_its_tenants_through()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: null, tenants: $"{OtherTid}, {Tid.ToUpperInvariant()}");
        await SeedAccountAsync(h);

        Assert.Equal(RenameStatus.Moved, (await h.Service().FollowAsync(Caller())).Aliases.Single().Status);
    }

    [Fact]
    public async Task A_dry_run_reports_the_whole_move_and_writes_nothing()
    {
        await using var h = await Harness.CreateAsync(Azurite.Memory, mode: "dryrun");
        await SeedAccountAsync(h);
        await h.Fixture.SeedAsync(RenameTable.TenantGroupAssignments, Assignment(N, Group));
        h.Devices.Add(new PushDevice { Scope = Tid, DeviceId = "d1", OwnerUpn = A, OwnerObjectId = Oid, OwnerHomeTenantId = Tid });
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, Tid, ""));

        // A token issued after the new UPN's unpinned binding was written may claim it (D-462).
        var outcome = await h.Service().FollowAsync(CallerIssued(DateTime.UtcNow));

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
        await SeedHeldAsync(h, RenameTable.GlobalAdmins, GlobalAdmin(A));
        await h.Fixture.SeedAsync(RenameTable.IdentityBindings, Binding(N, OtherTid, OtherOid));

        var outcome = await h.Service().FollowAsync(Caller());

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

    private static IEnumerable<string?> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString());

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
        private readonly DateTimeOffset _evidenceRequiredSince;

        private Harness(RenameStoreFixture fixture, string? mode, string? tenants, DateTimeOffset evidenceRequiredSince)
        {
            Fixture = fixture;
            _evidenceRequiredSince = evidenceRequiredSince;
            var settings = new Dictionary<string, string?>();
            if (mode != null)
                settings[PrincipalRenameService.ModeSetting] = mode;
            if (tenants != null)
                settings[PrincipalRenameService.TenantsSetting] = tenants;
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        }

        /// <summary>
        /// A fresh store; by default no row predates the evidence rule (D-458), so a row moves only with evidence or
        /// disabled, whatever the store's clock says.
        /// </summary>
        public static async Task<Harness> CreateAsync(string store, string? mode = null, string? tenants = null,
            DateTimeOffset? evidenceRequiredSince = null)
            => new(await RenameStoreFixture.CreateAsync(store), mode, tenants, evidenceRequiredSince ?? DateTimeOffset.MinValue);

        public RenameStoreFixture Fixture { get; }
        public List<OpsEventEntry> Events { get; } = new();
        public List<AuditCall> Audits { get; } = new();
        public FakeSignalRNotificationService SignalR { get; } = new();
        public List<PushDevice> Devices { get; } = new();
        public Dictionary<string, List<string>> GroupTenants { get; } = new();
        public RecordingMemoryCache Cache { get; } = new();
        public TestTimeProvider Clock { get; } = new(Start);

        /// <summary>What Microsoft Entra answers for a name's domain: the domains of the test names belong to the account's tenant.</summary>
        public StubEntraDomainOwnerLookup Entra { get; } = new StubEntraDomainOwnerLookup()
            .Owns("old.example", Tid).Owns("older.example", Tid).Owns("new.example", Tid);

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
                pin, Entra, Cache, NullLogger<PrincipalRenameService>.Instance, Clock, _evidenceRequiredSince);
        }

        private static PushDevice Copy(PushDevice d) => new()
        {
            Scope = d.Scope, DeviceId = d.DeviceId, OwnerUpn = d.OwnerUpn, OwnerObjectId = d.OwnerObjectId, OwnerHomeTenantId = d.OwnerHomeTenantId,
        };

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }
}
