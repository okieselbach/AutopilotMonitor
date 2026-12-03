using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// What the member pin and the bindings (D-456) rely on in <see cref="TableAdminRepository"/>, against real Table
/// Storage semantics: only the Azurite row exists, and it is skipped visibly when no emulator listens. Mocks cannot
/// show whether a typed merge writes a null column, or whether an upsert really drops columns.
/// </summary>
[Trait("Category", Azurite.Category)]
public class AdminRepositoryStorageTests
{
    private const string Tid = "cccccccc-0000-0000-0000-00000000000a";
    private const string Oid = "dddddddd-0000-0000-0000-00000000000a";
    private const string OtherOid = "dddddddd-0000-0000-0000-00000000000b";
    private const string Upn = "member@contoso.example";

    private static readonly string[] AdminTables =
    {
        Constants.TableNames.GlobalAdmins, Constants.TableNames.TenantAdmins, Constants.TableNames.McpUsers,
        Constants.TableNames.DelegatedAdmins, Constants.TableNames.TenantGroups,
        Constants.TableNames.TenantGroupAssignments, Constants.TableNames.AdminIdentityBindings,
    };

    private static TableAdminRepository Repository(AzuriteTables tables)
        => new(name => tables[name], NullLogger<TableAdminRepository>.Instance);

    [Theory, AzuriteStore]
    public async Task Adding_a_member_again_drops_the_pin_and_the_rename_stamps(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.AddTenantMemberAsync(Tid, Upn, "admin@contoso.example", Constants.TenantRoles.Operator, canManageBootstrapTokens: true);
        await repo.TryPinTenantMemberObjectIdAsync(Tid, Upn, Oid);
        await tables[Constants.TableNames.TenantAdmins].UpdateEntityAsync(
            new TableEntity(Tid, Upn) { ["RenamedFrom"] = "before@contoso.example", ["RenamedAt"] = DateTimeOffset.UtcNow },
            ETag.All, TableUpdateMode.Merge);

        await repo.AddTenantMemberAsync(Tid, Upn, "admin@contoso.example", Constants.TenantRoles.Admin);

        var row = (await tables[Constants.TableNames.TenantAdmins].GetEntityAsync<TableEntity>(Tid, Upn)).Value;
        Assert.Equal(Constants.TenantRoles.Admin, row.GetString("Role"));
        foreach (var column in new[] { "ObjectId", "ObjectIdPinnedDate", "RenamedFrom", "RenamedAt" })
            Assert.False(row.ContainsKey(column), column);
    }

    [Theory, AzuriteStore]
    public async Task A_typed_write_that_read_the_row_before_a_pin_keeps_the_pin(string store)
    {
        // The enable, disable and permission writers read the row, change one field and merge it back with ETag.All.
        // A pin that lands in between must survive: the null ObjectId of the stale read is never written.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.AddTenantMemberAsync(Tid, Upn, "admin@contoso.example", Constants.TenantRoles.Admin);
        var stale = (await tables[Constants.TableNames.TenantAdmins].GetEntityAsync<TenantAdminEntity>(Tid, Upn)).Value;

        await repo.TryPinTenantMemberObjectIdAsync(Tid, Upn, Oid);
        stale.Role = Constants.TenantRoles.Viewer;
        await tables[Constants.TableNames.TenantAdmins].UpdateEntityAsync(stale, ETag.All);

        var member = (await repo.GetTenantMemberAsync(Tid, Upn))!;
        Assert.Equal(Oid, member.ObjectId);
        Assert.Equal(Constants.TenantRoles.Viewer, member.Role);
        await repo.SetTenantMemberEnabledAsync(Tid, Upn, false);
        await repo.UpdateMemberPermissionsAsync(Tid, Upn, Constants.TenantRoles.Operator, canManageBootstrapTokens: true);
        Assert.Equal(Oid, (await repo.GetTenantMemberAsync(Tid, Upn))!.ObjectId);
    }

    [Theory, AzuriteStore]
    public async Task Two_concurrent_first_pins_leave_exactly_one_and_both_callers_see_it(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.AddTenantMemberAsync(Tid, Upn, "admin@contoso.example", Constants.TenantRoles.Admin);

        var results = await Task.WhenAll(
            repo.TryPinTenantMemberObjectIdAsync(Tid, Upn, Oid),
            repo.TryPinTenantMemberObjectIdAsync(Tid, Upn, OtherOid));

        var stored = (await repo.GetTenantMemberAsync(Tid, Upn))!.ObjectId;
        Assert.Contains(stored, new[] { Oid, OtherOid });
        Assert.All(results, r => Assert.Equal(stored, r!.ObjectId));
    }

    [Theory, AzuriteStore]
    public async Task Pinning_a_moved_binding_keeps_its_rename_stamps(string store)
    {
        // TryPinIdentityObjectIdAsync writes back with Replace: only declared columns survive it.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        var renamedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await tables[Constants.TableNames.AdminIdentityBindings].AddEntityAsync(new TableEntity(AdminIdentityBindingEntity.Partition, Upn)
        {
            ["Upn"] = Upn, ["TenantId"] = Tid, ["ObjectId"] = "", ["BoundBy"] = "operator@ops.example", ["BoundDate"] = renamedAt,
            ["RenamedFrom"] = "before@contoso.example", ["RenamedAt"] = renamedAt,
        });

        var pinned = await repo.TryPinIdentityObjectIdAsync(Upn, Tid, Oid);

        Assert.Equal(Oid, pinned!.ObjectId);
        var row = (await tables[Constants.TableNames.AdminIdentityBindings].GetEntityAsync<TableEntity>(AdminIdentityBindingEntity.Partition, Upn)).Value;
        Assert.Equal("before@contoso.example", row.GetString("RenamedFrom"));
        Assert.Equal(renamedAt, row.GetDateTimeOffset("RenamedAt"));
    }

    [Theory, AzuriteStore]
    public async Task A_binding_is_only_ever_inserted_never_overwritten_by_a_grant(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);

        Assert.True(await repo.TryAddIdentityBindingAsync(Upn, Tid, Oid, "operator@ops.example"));
        Assert.False(await repo.TryAddIdentityBindingAsync(Upn, "cccccccc-0000-0000-0000-00000000000b", null, "other@ops.example"));

        var binding = (await repo.GetIdentityBindingAsync(Upn))!;
        Assert.Equal((Tid, Oid, "operator@ops.example"), (binding.TenantId, binding.ObjectId, binding.BoundBy));
    }

    [Theory, AzuriteStore]
    public async Task Removing_a_platform_role_or_mcp_user_without_a_row_reports_it(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin);
        await repo.AddMcpUserAsync(Upn, "operator@ops.example");

        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, await repo.RemoveGlobalAdminAsync(Upn));
        Assert.Null(await repo.RemoveGlobalAdminAsync(Upn));
        Assert.True(await repo.RemoveMcpUserAsync(Upn));
        Assert.False(await repo.RemoveMcpUserAsync(Upn));
        Assert.False(await repo.SetMcpUserEnabledAsync(Upn, true));
    }

    // ── D-461: platform roles are granted once and changed only by the role setter ──

    [Theory, AzuriteStore]
    public async Task A_platform_grant_writes_its_role_and_a_second_grant_never_touches_the_row(string store)
    {
        // A merge onto the existing row rewrote it without a Role, and an empty Role reads as GlobalAdmin: granting
        // a reader again made a Global Admin.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);

        Assert.True(await repo.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalReader));
        Assert.False(await repo.AddGlobalAdminAsync(Upn, "other@ops.example", Constants.GlobalRoles.GlobalAdmin));

        var row = (await tables[Constants.TableNames.GlobalAdmins].GetEntityAsync<TableEntity>(GlobalAdminEntity.Partition, Upn)).Value;
        Assert.Equal((Constants.GlobalRoles.GlobalReader, "operator@ops.example"), (row.GetString("Role"), row.GetString("AddedBy")));
        Assert.Equal(Constants.GlobalRoles.GlobalReader, await repo.GetGlobalRoleAsync(Upn));
    }

    [Theory, AzuriteStore]
    public async Task The_role_setter_reports_the_previous_role_and_leaves_an_unchanged_row_unwritten(string store)
    {
        // An unchanged role keeps the row's ETag, so the rename evidence that names it stays valid (D-458). A row
        // written without a Role predates the reader tier and counts as GlobalAdmin.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        var table = tables[Constants.TableNames.GlobalAdmins];
        await table.AddEntityAsync(new TableEntity(GlobalAdminEntity.Partition, Upn) { ["Upn"] = Upn, ["IsEnabled"] = true });
        var stored = (await table.GetEntityAsync<TableEntity>(GlobalAdminEntity.Partition, Upn)).Value.ETag;

        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, await repo.SetGlobalRoleAsync(Upn, Constants.GlobalRoles.GlobalAdmin));
        Assert.Equal(stored, (await table.GetEntityAsync<TableEntity>(GlobalAdminEntity.Partition, Upn)).Value.ETag);

        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, await repo.SetGlobalRoleAsync(Upn, Constants.GlobalRoles.GlobalReader));
        Assert.Equal(Constants.GlobalRoles.GlobalReader, await repo.GetGlobalRoleAsync(Upn));
        Assert.Equal(Constants.GlobalRoles.GlobalReader, await repo.SetGlobalRoleAsync(Upn, Constants.GlobalRoles.GlobalAdmin));
        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, await repo.GetGlobalRoleAsync(Upn));

        Assert.Null(await repo.SetGlobalRoleAsync(Orphan, Constants.GlobalRoles.GlobalAdmin));
        Assert.False((await table.GetEntityIfExistsAsync<TableEntity>(GlobalAdminEntity.Partition, Orphan)).HasValue);
    }

    [Theory, AzuriteStore]
    public async Task A_role_change_or_removal_that_lost_a_race_reports_the_role_it_really_replaced(string store)
    {
        // Another Global Admin changes the role between this writer's read and its write: the ETag-conditional write
        // runs again on the fresh row, so the trail names the role that was there when this change landed.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var plain = Repository(tables);
        TableAdminRepository RacedBy(Func<Task> otherWriter) => new(
            name => name == Constants.TableNames.GlobalAdmins ? new RaceAfterFirstRead(tables[name], otherWriter) : tables[name],
            NullLogger<TableAdminRepository>.Instance);
        await plain.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin);

        // Both demote: the second to land replaced a reader, so it reports no change and raises no second event.
        var previous = await RacedBy(() => plain.SetGlobalRoleAsync(Upn, Constants.GlobalRoles.GlobalReader))
            .SetGlobalRoleAsync(Upn, Constants.GlobalRoles.GlobalReader);

        Assert.Equal(Constants.GlobalRoles.GlobalReader, previous);
        Assert.Equal(Constants.GlobalRoles.GlobalReader, await plain.GetGlobalRoleAsync(Upn));

        var removed = await RacedBy(() => plain.SetGlobalRoleAsync(Upn, Constants.GlobalRoles.GlobalAdmin))
            .RemoveGlobalAdminAsync(Upn);

        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, removed);
        Assert.Null(await plain.GetGlobalRoleAsync(Upn));
    }

    // ── D-458: bindings live exactly as long as their roles; edits never overwrite a newer row ──

    private const string Orphan = "gone@contoso.example";
    private const string Group = "0123456789abcdef0123456789abcdef";

    [Theory, AzuriteStore]
    public async Task A_binding_goes_only_once_its_upn_holds_no_cross_tenant_row(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.TryAddIdentityBindingAsync(Upn, Tid, Oid, "operator@ops.example");
        await repo.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin);
        await repo.AssignGroupAsync(Upn, Group, Constants.DelegatedRoles.DelegatedReader, isEnabled: false, "operator@ops.example");

        Assert.Equal(new[] { Constants.TableNames.GlobalAdmins, Constants.TableNames.TenantGroupAssignments }, await repo.GetCrossTenantRowTablesAsync(Upn));
        Assert.False(await repo.RemoveIdentityBindingIfUnusedAsync(Upn, writtenBefore: null));

        await repo.RemoveGlobalAdminAsync(Upn);
        Assert.False(await repo.RemoveIdentityBindingIfUnusedAsync(Upn, writtenBefore: null)); // a disabled row still counts
        await repo.UnassignGroupAsync(Upn, Group);

        Assert.Empty(await repo.GetCrossTenantRowTablesAsync(Upn));
        Assert.False(await repo.RemoveIdentityBindingIfUnusedAsync(Upn, writtenBefore: DateTimeOffset.UtcNow.AddHours(-1))); // too young for the sweep
        Assert.True(await repo.RemoveIdentityBindingIfUnusedAsync(Upn, writtenBefore: null));
        Assert.Null(await repo.GetIdentityBindingAsync(Upn));
    }

    [Theory, AzuriteStore]
    public async Task Rows_without_a_binding_go_once_they_are_old_enough_and_bound_rows_stay(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.TryAddIdentityBindingAsync(Upn, Tid, Oid, "operator@ops.example");
        await repo.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin);
        await repo.AddMcpUserAsync(Orphan, "operator@ops.example");
        await repo.UpsertDelegatedAdminAsync(Orphan, OtherTid, Constants.DelegatedRoles.DelegatedReader, Constants.DelegatedStatus.Active,
            Constants.DelegatedSource.CustomerDelegated, "operator@ops.example");
        // A row outside the role partition of a single-partition table is not a role row and is never touched.
        await tables[Constants.TableNames.GlobalAdmins].AddEntityAsync(new TableEntity("Other", Orphan) { ["Note"] = "not a role" });

        Assert.Empty(await repo.RemoveRowsWithoutBindingAsync(DateTimeOffset.UtcNow.AddHours(-1)));

        var removed = await repo.RemoveRowsWithoutBindingAsync(DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Equal(new[]
        {
            $"{Constants.TableNames.McpUsers} {McpUserEntity.Partition}/{Orphan}",
            $"{Constants.TableNames.DelegatedAdmins} {Orphan}/{OtherTid}",
        }, removed);
        Assert.Null(await repo.GetMcpUserAsync(Orphan));
        Assert.Empty(await repo.GetDelegatedTenantsAsync(Orphan));
        Assert.Equal(Constants.GlobalRoles.GlobalAdmin, await repo.GetGlobalRoleAsync(Upn));
        Assert.True((await tables[Constants.TableNames.GlobalAdmins].GetEntityIfExistsAsync<TableEntity>("Other", Orphan)).HasValue);
    }

    [Theory, AzuriteStore]
    public async Task An_edit_that_read_the_row_before_the_member_was_added_again_never_restores_the_old_pin(string store)
    {
        // Adding the member again hands the entry to whoever signs in next (D-456). An edit that read the row before that
        // applies its change to the new row and never writes the old one back with its pin.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var plain = Repository(tables);
        await plain.AddTenantMemberAsync(Tid, Upn, "admin@contoso.example", Constants.TenantRoles.Operator);
        await plain.TryPinTenantMemberObjectIdAsync(Tid, Upn, Oid);
        var racing = new TableAdminRepository(
            name => name == Constants.TableNames.TenantAdmins
                ? new RaceAfterFirstRead(tables[name], () => plain.AddTenantMemberAsync(Tid, Upn, "admin@contoso.example", Constants.TenantRoles.Viewer))
                : tables[name],
            NullLogger<TableAdminRepository>.Instance);

        Assert.True(await racing.UpdateMemberPermissionsAsync(Tid, Upn, Constants.TenantRoles.Admin, canManageBootstrapTokens: false));

        var member = (await plain.GetTenantMemberAsync(Tid, Upn))!;
        Assert.Equal(Constants.TenantRoles.Admin, member.Role);
        Assert.Null(member.ObjectId);
    }

    [Theory, AzuriteStore]
    public async Task Setting_an_mcp_user_back_to_the_inherited_plan_clears_the_override(string store)
    {
        // A merge never writes a null column: back to "inherit" kept the old plan before this was a replace.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.AddMcpUserAsync(Upn, "operator@ops.example");
        await repo.SetMcpUserUsagePlanAsync(Upn, "pro");
        Assert.Equal("pro", (await repo.GetMcpUserAsync(Upn))!.UsagePlan);

        Assert.True(await repo.SetMcpUserUsagePlanAsync(Upn, null));

        var user = (await repo.GetMcpUserAsync(Upn))!;
        Assert.Null(user.UsagePlan);
        Assert.True(user.IsEnabled);
        Assert.Equal("operator@ops.example", user.AddedBy);
    }

    [Theory, AzuriteStore]
    public async Task A_grant_on_a_name_whose_history_shows_a_previous_holder_leaves_that_account_no_anchor(string store)
    {
        // The finding's second test, end to end on storage: the newest sign-in under the name is an account that left it.
        // The grant binds the home tenant only; the account's rename follower finds no anchor to carry the grant with.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var (repo, globalAdmins) = Services(tables);

        await globalAdmins.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin, Tid, objectId: null, new SignInHint(Oid, DateTime.UtcNow));

        Assert.False((await repo.GetIdentityBindingAsync(Upn))!.IsObjectIdPinned);
        Assert.Empty(await RenameStore(tables).FindBindingAnchorsAsync(Tid, Oid));
    }

    [Theory, AzuriteStore]
    public async Task Removing_the_last_role_releases_the_pin_so_a_later_grant_binds_the_names_next_holder(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var (repo, globalAdmins) = Services(tables);
        await globalAdmins.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin, Tid, objectId: Oid);
        Assert.Equal(Oid, (await repo.GetIdentityBindingAsync(Upn))!.ObjectId);

        Assert.NotNull(await globalAdmins.RemoveGlobalAdminAsync(Upn));
        Assert.Null(await repo.GetIdentityBindingAsync(Upn));

        // The history still names the first holder; the new grant does not inherit its pin.
        await globalAdmins.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin, Tid, objectId: null, new SignInHint(Oid, DateTime.UtcNow));
        Assert.False((await repo.GetIdentityBindingAsync(Upn))!.IsObjectIdPinned);
        Assert.Empty(await RenameStore(tables).FindBindingAnchorsAsync(Tid, Oid));
    }

    [Theory, AzuriteStore]
    public async Task A_release_that_counted_the_rows_before_a_grant_wrote_its_row_loses_to_the_grants_stamp(string store)
    {
        // The release reads the binding and finds no row; the grant writes its row and stamps the binding before the
        // release deletes. The release's delete is conditional on the version it read, so the binding stays (D-458).
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var (repo, globalAdmins) = Services(tables);
        await repo.TryAddIdentityBindingAsync(Upn, Tid, Oid, "operator@ops.example");
        var racing = new RaceBeforeFirstDelete(tables[Constants.TableNames.AdminIdentityBindings],
            () => globalAdmins.AddGlobalAdminAsync(Upn, "operator@ops.example", Constants.GlobalRoles.GlobalAdmin, Tid, objectId: null));
        var releasing = new TableAdminRepository(name => name == Constants.TableNames.AdminIdentityBindings ? racing : tables[name],
            NullLogger<TableAdminRepository>.Instance);

        Assert.False(await releasing.RemoveIdentityBindingIfUnusedAsync(Upn, writtenBefore: null));

        Assert.Equal(Oid, (await repo.GetIdentityBindingAsync(Upn))!.ObjectId);
        Assert.Equal(new[] { Constants.TableNames.GlobalAdmins }, await repo.GetCrossTenantRowTablesAsync(Upn));
    }

    [Theory, AzuriteStore]
    public async Task The_grants_stamp_lands_on_a_stored_binding_and_never_creates_one(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);

        Assert.False(await repo.TouchIdentityBindingAsync(Upn));
        Assert.Null(await repo.GetIdentityBindingAsync(Upn));

        await repo.TryAddIdentityBindingAsync(Upn, Tid, Oid, "operator@ops.example");
        Assert.True(await repo.TouchIdentityBindingAsync(Upn));
        var stored = (await tables[Constants.TableNames.AdminIdentityBindings].GetEntityAsync<AdminIdentityBindingEntity>(
            AdminIdentityBindingEntity.Partition, Upn)).Value;
        Assert.Equal(Oid, stored.ObjectId);
        Assert.NotNull(stored.LastGrantedAt);
    }

    [Theory, AzuriteStore]
    public async Task A_binding_is_listed_under_its_row_key_whatever_its_upn_column_says(string store)
    {
        // Every lookup goes by the row key; the leftover sweep must judge the same UPN the lookups resolve (D-458).
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await tables[Constants.TableNames.AdminIdentityBindings].AddEntityAsync(new TableEntity(AdminIdentityBindingEntity.Partition, Upn)
        {
            ["Upn"] = "someone.else@contoso.example", ["TenantId"] = Tid, ["ObjectId"] = Oid, ["BoundBy"] = "operator@ops.example",
            ["BoundDate"] = DateTime.UtcNow,
        });

        Assert.Equal(Upn, Assert.Single(await repo.GetAllIdentityBindingsAsync()).Upn);
    }

    // ── D-462: a person's first sign-in pins only with a token issued after the binding's last write ──

    [Theory, AzuriteStore]
    public async Task A_sign_in_pins_only_with_a_token_issued_after_the_binding_as_stored(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.TryAddIdentityBindingAsync(Upn, Tid, objectId: null, "operator@ops.example");
        var written = (await repo.GetIdentityBindingAsync(Upn))!.WrittenAt!.Value.UtcDateTime;

        Assert.False((await repo.TryPinOnSignInAsync(Upn, Tid, OtherOid, written.AddMinutes(-30)))!.IsObjectIdPinned);
        Assert.False((await repo.GetIdentityBindingAsync(Upn))!.IsObjectIdPinned);

        Assert.Equal(Oid, (await repo.TryPinOnSignInAsync(Upn, Tid, Oid, written))!.ObjectId);
        Assert.Equal(Oid, (await repo.GetIdentityBindingAsync(Upn))!.ObjectId);
    }

    [Theory, AzuriteStore]
    public async Task Every_write_of_a_binding_moves_the_time_a_token_must_follow(string store)
    {
        // A second grant's stamp and a rebind write the row: a token issued before the latest write may predate a change
        // of hands, so the binding's write time is the row's last-modified time, not its creation.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var repo = Repository(tables);
        await repo.TryAddIdentityBindingAsync(Upn, Tid, objectId: null, "operator@ops.example");
        var created = (await repo.GetIdentityBindingAsync(Upn))!.WrittenAt!.Value;

        await Task.Delay(TimeSpan.FromMilliseconds(20));
        await repo.TouchIdentityBindingAsync(Upn);
        var stamped = (await repo.GetIdentityBindingAsync(Upn))!.WrittenAt!.Value;
        await Task.Delay(TimeSpan.FromMilliseconds(20));
        await repo.UpsertIdentityBindingAsync(Upn, Tid, objectId: null, "operator@ops.example");
        var rebound = (await repo.GetIdentityBindingAsync(Upn))!.WrittenAt!.Value;

        Assert.True(stamped > created);
        Assert.True(rebound > stamped);
    }

    [Theory, AzuriteStore]
    public async Task A_rebind_between_the_pins_read_and_its_write_is_never_pinned_over(string store)
    {
        // The pin judges the row it read and writes conditionally on exactly that version: a rebind that lands in between
        // makes the write fail, and the pass runs again on the rebound row. Pinned to the account the operator named, that
        // row is returned for the caller to compare, never overwritten.
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var plain = Repository(tables);
        await plain.TryAddIdentityBindingAsync(Upn, Tid, objectId: null, "operator@ops.example");
        var racing = RacedOnBindings(tables, () => plain.UpsertIdentityBindingAsync(Upn, Tid, Oid, "rebind@ops.example"));

        var seen = (await racing.TryPinOnSignInAsync(Upn, Tid, OtherOid, DateTime.UtcNow))!;

        Assert.Equal(Oid, seen.ObjectId);
        Assert.Equal("rebind@ops.example", seen.BoundBy);
        Assert.Equal(Oid, (await plain.GetIdentityBindingAsync(Upn))!.ObjectId);
    }

    [Theory, AzuriteStore]
    public async Task A_grants_stamp_between_the_pins_read_and_its_write_still_pins_a_token_that_follows_it(string store)
    {
        // The stamp makes the conditional write fail; the pass runs again on the stamped row, which the token follows too,
        // so the first sign-in still pins instead of being sent off for a token it already has (D-462).
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(AdminTables);
        var plain = Repository(tables);
        await plain.TryAddIdentityBindingAsync(Upn, Tid, objectId: null, "operator@ops.example");
        var racing = RacedOnBindings(tables, () => plain.TouchIdentityBindingAsync(Upn));

        var seen = (await racing.TryPinOnSignInAsync(Upn, Tid, Oid, DateTime.UtcNow))!;

        Assert.Equal(Oid, seen.ObjectId);
        Assert.Equal(Oid, (await plain.GetIdentityBindingAsync(Upn))!.ObjectId);
    }

    /// <summary>A repository whose identity-binding table lets <paramref name="otherWriter"/> act once, right after the first read.</summary>
    private static TableAdminRepository RacedOnBindings(AzuriteTables tables, Func<Task> otherWriter) => new(
        name => name == Constants.TableNames.AdminIdentityBindings ? new RaceAfterFirstRead(tables[name], otherWriter) : tables[name],
        NullLogger<TableAdminRepository>.Instance);

    private const string OtherTid = "cccccccc-0000-0000-0000-00000000000b";

    private static (TableAdminRepository Repo, GlobalAdminService GlobalAdmins) Services(AzuriteTables tables)
    {
        var repo = Repository(tables);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var bindings = new AdminIdentityBindingService(repo, cache, NullLogger<AdminIdentityBindingService>.Instance);
        return (repo, new GlobalAdminService(repo, bindings, cache, NullLogger<GlobalAdminService>.Instance));
    }

    private static TablePrincipalRenameStore RenameStore(AzuriteTables tables)
        => new(table => tables[TablePrincipalRenameStore.TableName(table)]);

    /// <summary>Forwards a read-modify-write to the real table and lets another writer act once, right after the first read.</summary>
    private sealed class RaceAfterFirstRead : TableClient
    {
        private readonly TableClient _inner;
        private Func<Task>? _afterFirstRead;

        public RaceAfterFirstRead(TableClient inner, Func<Task> afterFirstRead)
        {
            _inner = inner;
            _afterFirstRead = afterFirstRead;
        }

        public override async Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey, IEnumerable<string>? select = null,
            CancellationToken cancellationToken = default)
        {
            var read = await _inner.GetEntityAsync<T>(partitionKey, rowKey, select, cancellationToken);
            var race = Interlocked.Exchange(ref _afterFirstRead, null);
            if (race != null)
                await race();
            return read;
        }

        public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
            => _inner.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);

        public override Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch = default,
            CancellationToken cancellationToken = default)
            => _inner.DeleteEntityAsync(partitionKey, rowKey, ifMatch, cancellationToken);
    }

    /// <summary>Forwards the reads and the delete of a release to the real table, and lets another writer act once, right before the delete.</summary>
    private sealed class RaceBeforeFirstDelete : TableClient
    {
        private readonly TableClient _inner;
        private Func<Task>? _beforeFirstDelete;

        public RaceBeforeFirstDelete(TableClient inner, Func<Task> beforeFirstDelete)
        {
            _inner = inner;
            _beforeFirstDelete = beforeFirstDelete;
        }

        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey, IEnumerable<string>? select = null,
            CancellationToken cancellationToken = default)
            => _inner.GetEntityIfExistsAsync<T>(partitionKey, rowKey, select, cancellationToken);

        public override async Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch = default,
            CancellationToken cancellationToken = default)
        {
            var race = Interlocked.Exchange(ref _beforeFirstDelete, null);
            if (race != null)
                await race();
            return await _inner.DeleteEntityAsync(partitionKey, rowKey, ifMatch, cancellationToken);
        }
    }
}
