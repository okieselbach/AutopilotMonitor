using AutopilotMonitor.Functions.Services.PrincipalRename;
using AutopilotMonitor.Functions.Tests.Storage;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>
/// The storage semantics the move protocol of D-456 relies on, against the real store on Azurite and against the
/// in-memory double the service tests use. Both rows of each theory must agree: that is what makes the double's
/// answers in the service tests worth anything.
/// </summary>
[Trait("Category", Azurite.Category)]
public class PrincipalRenameStoreContractTests
{
    private const string Tid = "aaaaaaaa-0000-0000-0000-000000000001";
    private const string OtherTid = "aaaaaaaa-0000-0000-0000-000000000002";
    private const string Oid = "bbbbbbbb-0000-0000-0000-000000000001";
    private const string OtherOid = "bbbbbbbb-0000-0000-0000-000000000002";

    private static TableEntity Row(string pk, string rk, params (string Key, object Value)[] columns)
    {
        var row = new TableEntity(pk, rk);
        foreach (var (key, value) in columns)
            row[key] = value;
        return row;
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Get_returns_the_row_with_its_etag_and_null_for_a_missing_one(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.GlobalAdmins, Row("GlobalAdmins", "a@x.example", ("Upn", "a@x.example")));

        var row = await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example");

        Assert.NotNull(row);
        Assert.Equal("a@x.example", row!.GetString("Upn"));
        Assert.NotEqual(default, row.ETag);
        Assert.Null(await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "missing@x.example"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Insert_onto_a_taken_key_answers_exists_and_keeps_the_stored_row(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);

        Assert.Equal(RowWriteResult.Done, await f.Store.InsertAsync(RenameTable.McpUsers, Row("McpUsers", "n@x.example", ("UsagePlan", "first"))));
        Assert.Equal(RowWriteResult.Exists, await f.Store.InsertAsync(RenameTable.McpUsers, Row("McpUsers", "n@x.example", ("UsagePlan", "second"))));

        var stored = await f.Store.GetAsync(RenameTable.McpUsers, "McpUsers", "n@x.example");
        Assert.Equal("first", stored!.GetString("UsagePlan"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Delete_is_conditional_on_the_etag_it_was_read_with(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.DelegatedAdmins, Row("a@x.example", OtherTid, ("IsEnabled", true)));
        var read = (await f.Store.GetAsync(RenameTable.DelegatedAdmins, "a@x.example", OtherTid))!;

        // A revoke-and-regrant (or a disable) between read and delete: the delete must not go through.
        var changed = RenameRows.Patch(read);
        changed["IsEnabled"] = false;
        Assert.Equal(RowWriteResult.Done, await f.Store.MergeAsync(RenameTable.DelegatedAdmins, changed));
        Assert.Equal(RowWriteResult.Changed, await f.Store.DeleteAsync(RenameTable.DelegatedAdmins, read));
        Assert.NotNull(await f.Store.GetAsync(RenameTable.DelegatedAdmins, "a@x.example", OtherTid));

        var fresh = (await f.Store.GetAsync(RenameTable.DelegatedAdmins, "a@x.example", OtherTid))!;
        Assert.Equal(RowWriteResult.Done, await f.Store.DeleteAsync(RenameTable.DelegatedAdmins, fresh));
        Assert.Equal(RowWriteResult.Gone, await f.Store.DeleteAsync(RenameTable.DelegatedAdmins, fresh));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Merge_writes_the_given_columns_keeps_the_rest_and_is_conditional(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("Role", "Admin"), ("ObjectId", Oid)));
        var read = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;

        var patch = RenameRows.Patch(read);
        patch["RenamedFrom"] = "old@x.example";
        Assert.Equal(RowWriteResult.Done, await f.Store.MergeAsync(RenameTable.TenantAdmins, patch));

        var merged = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;
        Assert.Equal("Admin", merged.GetString("Role"));
        Assert.Equal(Oid, merged.GetString("ObjectId"));
        Assert.Equal("old@x.example", merged.GetString("RenamedFrom"));

        // The first merge changed the ETag and handed the new one back on its patch: a second one with the stale read is refused.
        Assert.Equal(merged.ETag, patch.ETag);
        var stale = RenameRows.Patch(read);
        stale["RenamedFrom"] = "other@x.example";
        Assert.Equal(RowWriteResult.Changed, await f.Store.MergeAsync(RenameTable.TenantAdmins, stale));

        Assert.Equal(RowWriteResult.Done, await f.Store.DeleteAsync(RenameTable.TenantAdmins, merged));
        var gone = RenameRows.Patch(merged);
        gone["Role"] = "Operator";
        Assert.Equal(RowWriteResult.Gone, await f.Store.MergeAsync(RenameTable.TenantAdmins, gone));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Move_within_a_partition_deletes_the_source_and_inserts_the_target_together(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.GlobalAdmins, Row("GlobalAdmins", "a@x.example", ("Upn", "a@x.example"), ("Role", "GlobalReader"), ("IsEnabled", false)));
        var source = (await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"))!;

        var copy = RenameRows.Copy(source, "GlobalAdmins", "n@x.example", "n@x.example", "a@x.example", null);
        Assert.Equal(RowWriteResult.Done, await f.Store.MoveWithinPartitionAsync(RenameTable.GlobalAdmins, source, copy));

        Assert.Null(await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"));
        var moved = (await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "n@x.example"))!;
        Assert.Equal("n@x.example", moved.GetString("Upn"));
        Assert.Equal("GlobalReader", moved.GetString("Role"));
        Assert.False(moved.GetBoolean("IsEnabled"));
        Assert.Equal("a@x.example", moved.GetString("RenamedFrom"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Move_with_a_changed_source_writes_nothing(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("Upn", "a@x.example"), ("IsEnabled", true)));
        var source = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;
        var disable = RenameRows.Patch(source);
        disable["IsEnabled"] = false;
        await f.Store.MergeAsync(RenameTable.TenantAdmins, disable);

        var copy = RenameRows.Copy(source, Tid, "n@x.example", "n@x.example", "a@x.example", null);
        Assert.Equal(RowWriteResult.Changed, await f.Store.MoveWithinPartitionAsync(RenameTable.TenantAdmins, source, copy));

        Assert.False((await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!.GetBoolean("IsEnabled"));
        Assert.Null(await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "n@x.example"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Move_of_a_revoked_source_answers_gone_and_writes_nothing(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.McpUsers, Row("McpUsers", "a@x.example", ("Upn", "a@x.example")));
        var source = (await f.Store.GetAsync(RenameTable.McpUsers, "McpUsers", "a@x.example"))!;
        await f.Store.DeleteAsync(RenameTable.McpUsers, source);

        var copy = RenameRows.Copy(source, "McpUsers", "n@x.example", "n@x.example", "a@x.example", null);
        Assert.Equal(RowWriteResult.Gone, await f.Store.MoveWithinPartitionAsync(RenameTable.McpUsers, source, copy));
        Assert.Null(await f.Store.GetAsync(RenameTable.McpUsers, "McpUsers", "n@x.example"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Move_onto_an_existing_target_answers_exists_and_keeps_both_rows(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.GlobalAdmins, Row("GlobalAdmins", "a@x.example", ("Upn", "a@x.example"), ("Role", "GlobalAdmin")));
        await f.SeedAsync(RenameTable.GlobalAdmins, Row("GlobalAdmins", "n@x.example", ("Upn", "n@x.example"), ("Role", "GlobalReader")));
        var source = (await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"))!;

        var copy = RenameRows.Copy(source, "GlobalAdmins", "n@x.example", "n@x.example", "a@x.example", null);
        Assert.Equal(RowWriteResult.Exists, await f.Store.MoveWithinPartitionAsync(RenameTable.GlobalAdmins, source, copy));

        Assert.NotNull(await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"));
        Assert.Equal("GlobalReader", (await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "n@x.example"))!.GetString("Role"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Two_moves_of_the_same_source_land_exactly_once(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("Upn", "a@x.example")));
        var first = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;
        var second = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;

        var results = await Task.WhenAll(
            f.Store.MoveWithinPartitionAsync(RenameTable.TenantAdmins, first, RenameRows.Copy(first, Tid, "n@x.example", "n@x.example", "a@x.example", null)),
            f.Store.MoveWithinPartitionAsync(RenameTable.TenantAdmins, second, RenameRows.Copy(second, Tid, "n@x.example", "n@x.example", "a@x.example", null)));

        Assert.Single(results, r => r == RowWriteResult.Done);
        Assert.Single(results, r => r != RowWriteResult.Done);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_copy_keeps_every_column_and_its_type(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        var when = new DateTimeOffset(2026, 11, 30, 8, 15, 0, TimeSpan.Zero);
        var id = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
        await f.SeedAsync(RenameTable.TenantGroupAssignments, Row("a@x.example", "group1",
            ("Upn", "a@x.example"), ("Role", "DelegatedAdmin"), ("IsEnabled", false), ("AssignedDate", when),
            ("UnknownText", "kept"), ("UnknownInt", 7), ("UnknownLong", 9_000_000_000L), ("UnknownDouble", 2.5),
            ("UnknownGuid", id), ("UnknownBinary", new byte[] { 1, 2, 3 })));
        var source = (await f.Store.GetAsync(RenameTable.TenantGroupAssignments, "a@x.example", "group1"))!;

        var stamped = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(RowWriteResult.Done, await f.Store.InsertAsync(RenameTable.TenantGroupAssignments,
            RenameRows.Copy(source, "n@x.example", "group1", "n@x.example", "a@x.example", stamped)));

        var copy = (await f.Store.GetAsync(RenameTable.TenantGroupAssignments, "n@x.example", "group1"))!;
        Assert.Equal("n@x.example", copy.GetString("Upn"));
        Assert.Equal("DelegatedAdmin", copy.GetString("Role"));
        Assert.False(copy.GetBoolean("IsEnabled"));
        Assert.Equal(when, copy.GetDateTimeOffset("AssignedDate"));
        Assert.Equal("kept", copy.GetString("UnknownText"));
        Assert.Equal(7, copy.GetInt32("UnknownInt"));
        Assert.Equal(9_000_000_000L, copy.GetInt64("UnknownLong"));
        Assert.Equal(2.5, copy.GetDouble("UnknownDouble"));
        Assert.Equal(id, copy.GetGuid("UnknownGuid"));
        Assert.Equal(new byte[] { 1, 2, 3 }, copy.GetBinary("UnknownBinary"));
        Assert.Equal("a@x.example", copy.GetString("RenamedFrom"));
        Assert.Equal(stamped.UtcDateTime, RenameRows.Utc(copy, "RenamedAt"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_null_column_in_a_merge_leaves_the_stored_value(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("ObjectId", Oid), ("Role", "Admin")));
        var read = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;

        var patch = RenameRows.Patch(read);
        patch["Role"] = "Operator";
        patch["ObjectId"] = null;
        Assert.Equal(RowWriteResult.Done, await f.Store.MergeAsync(RenameTable.TenantAdmins, patch));

        var merged = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;
        Assert.Equal("Operator", merged.GetString("Role"));
        Assert.Equal(Oid, merged.GetString("ObjectId"));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Binding_anchors_are_the_bindings_pinned_to_that_tenant_and_object_id(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.IdentityBindings, Row("Bindings", "a@x.example", ("TenantId", Tid), ("ObjectId", Oid)));
        await f.SeedAsync(RenameTable.IdentityBindings, Row("Bindings", "b@x.example", ("TenantId", Tid), ("ObjectId", OtherOid)));
        await f.SeedAsync(RenameTable.IdentityBindings, Row("Bindings", "c@x.example", ("TenantId", OtherTid), ("ObjectId", Oid)));
        await f.SeedAsync(RenameTable.IdentityBindings, Row("Bindings", "d@x.example", ("TenantId", Tid), ("ObjectId", "")));

        var anchors = await f.Store.FindBindingAnchorsAsync(Tid.ToUpperInvariant(), Oid.ToUpperInvariant());

        Assert.Equal(new[] { "a@x.example" }, anchors.Select(a => a.RowKey));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Member_anchors_are_the_rows_of_the_tenant_partition_pinned_to_the_object_id(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("ObjectId", Oid)));
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "b@x.example", ("ObjectId", OtherOid)));
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "c@x.example", ("Role", "Admin")));
        await f.SeedAsync(RenameTable.TenantAdmins, Row(OtherTid, "a@x.example", ("ObjectId", Oid)));

        var anchors = await f.Store.FindMemberAnchorsAsync(Tid, Oid);

        Assert.Equal(new[] { "a@x.example" }, anchors.Select(a => a.RowKey));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_conditional_write_without_the_read_etag_is_refused_before_it_reaches_storage(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.GlobalAdmins, Row("GlobalAdmins", "a@x.example", ("Upn", "a@x.example")));
        var unread = Row("GlobalAdmins", "a@x.example");
        var wildcard = Row("GlobalAdmins", "a@x.example");
        wildcard.ETag = ETag.All;

        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.DeleteAsync(RenameTable.GlobalAdmins, unread));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.DeleteAsync(RenameTable.GlobalAdmins, wildcard));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.MergeAsync(RenameTable.GlobalAdmins, unread));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.MoveWithinPartitionAsync(RenameTable.GlobalAdmins, unread, Row("GlobalAdmins", "n@x.example")));
        Assert.NotNull(await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"));
    }

    // ── The evidence relies on these (D-458) ──────────────────────────────────

    [Theory, MemoryStore, AzuriteStore]
    public async Task Every_write_moves_the_server_timestamp_and_every_read_carries_it(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("Role", "Viewer"), ("ObjectId", Oid)));
        var first = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;
        Assert.NotNull(first.Timestamp);
        Assert.Equal(first.Timestamp, (await f.Store.FindMemberAnchorsAsync(Tid, Oid)).Single().Timestamp);

        await Task.Delay(20);
        Assert.Equal(RowWriteResult.Done, await f.Store.MergeAsync(RenameTable.TenantAdmins, new TableEntity(Tid, "a@x.example") { ETag = first.ETag, ["Role"] = "Admin" }));

        var second = (await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!;
        Assert.True(second.Timestamp > first.Timestamp);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_write_that_succeeds_hands_back_the_version_a_later_read_shows(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);

        var inserted = Row("McpUsers", "a@x.example", ("UsagePlan", "pro"));
        Assert.Equal(RowWriteResult.Done, await f.Store.InsertAsync(RenameTable.McpUsers, inserted));
        Assert.Equal((await f.Store.GetAsync(RenameTable.McpUsers, "McpUsers", "a@x.example"))!.ETag, inserted.ETag);

        var patch = new TableEntity("McpUsers", "a@x.example") { ETag = inserted.ETag, ["UsagePlan"] = "unlimited" };
        Assert.Equal(RowWriteResult.Done, await f.Store.MergeAsync(RenameTable.McpUsers, patch));
        var merged = (await f.Store.GetAsync(RenameTable.McpUsers, "McpUsers", "a@x.example"))!;
        Assert.Equal(merged.ETag, patch.ETag);
        Assert.NotEqual(inserted.ETag, patch.ETag);

        // The target of a move gets the version from inside the transaction.
        var target = Row("McpUsers", "n@x.example", ("UsagePlan", "unlimited"));
        Assert.Equal(RowWriteResult.Done, await f.Store.MoveWithinPartitionAsync(RenameTable.McpUsers, merged, target));
        Assert.Equal((await f.Store.GetAsync(RenameTable.McpUsers, "McpUsers", "n@x.example"))!.ETag, target.ETag);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task A_query_and_a_point_read_name_the_same_version(string store)
    {
        // Evidence recorded from a query result is checked against point reads and the other way round.
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.TenantAdmins, Row(Tid, "a@x.example", ("ObjectId", Oid)));
        await f.SeedAsync(RenameTable.DelegatedAdmins, Row("a@x.example", OtherTid, ("IsEnabled", true)));

        Assert.Equal((await f.Store.GetAsync(RenameTable.TenantAdmins, Tid, "a@x.example"))!.ETag,
            (await f.Store.FindMemberAnchorsAsync(Tid, Oid)).Single().ETag);
        Assert.Equal((await f.Store.GetAsync(RenameTable.DelegatedAdmins, "a@x.example", OtherTid))!.ETag,
            (await f.Store.GetPartitionAsync(RenameTable.DelegatedAdmins, "a@x.example")).Single().ETag);
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Evidence_is_found_by_its_account_only_and_names_one_version_for_good(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        await f.SeedAsync(RenameTable.GlobalAdmins, Row("GlobalAdmins", "a@x.example", ("Role", "GlobalReader")));
        var read = (await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"))!;
        foreach (var (tenantId, objectId) in new[] { (Tid, Oid), (Tid, OtherOid), (OtherTid, Oid) })
            await f.Store.RecordEvidenceAsync(RenameEvidence.For(tenantId, objectId, RenameTable.GlobalAdmins, read, DateTimeOffset.UtcNow));

        var evidence = Assert.Single(await f.Store.FindEvidenceAsync(Tid.ToUpperInvariant(), Oid));
        Assert.True(RenameEvidence.Matches(evidence, read));
        Assert.Equal((RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"), RenameEvidence.RoleOf(evidence));

        // Changed and changed back: the content is the old one, the version never is.
        await f.ChangeAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example", "Role", "GlobalAdmin");
        await f.ChangeAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example", "Role", "GlobalReader");
        Assert.False(RenameEvidence.Matches(evidence, (await f.Store.GetAsync(RenameTable.GlobalAdmins, "GlobalAdmins", "a@x.example"))!));
    }

    [Theory, MemoryStore, AzuriteStore]
    public async Task Evidence_keys_never_collide_and_a_new_record_replaces_the_old_one(string store)
    {
        await using var f = await RenameStoreFixture.CreateAsync(store);
        // Without escaping, both rows would make the key "...|DelegatedAdmins|a@x.example|t|1".
        await f.SeedAsync(RenameTable.DelegatedAdmins, Row("a@x.example", "t|1", ("IsEnabled", true)));
        await f.SeedAsync(RenameTable.DelegatedAdmins, Row("a@x.example|t", "1", ("IsEnabled", true)));
        var rows = (await f.Store.GetPartitionAsync(RenameTable.DelegatedAdmins, "a@x.example"))
            .Concat(await f.Store.GetPartitionAsync(RenameTable.DelegatedAdmins, "a@x.example|t"));
        foreach (var row in rows)
            await f.Store.RecordEvidenceAsync(RenameEvidence.For(Tid, Oid, RenameTable.DelegatedAdmins, row, DateTimeOffset.UtcNow));
        Assert.Equal(2, (await f.Store.FindEvidenceAsync(Tid, Oid)).Count);

        await f.ChangeAsync(RenameTable.DelegatedAdmins, "a@x.example", "t|1", "IsEnabled", false);
        var changed = (await f.Store.GetAsync(RenameTable.DelegatedAdmins, "a@x.example", "t|1"))!;
        await f.Store.RecordEvidenceAsync(RenameEvidence.For(Tid, Oid, RenameTable.DelegatedAdmins, changed, DateTimeOffset.UtcNow));

        var all = await f.Store.FindEvidenceAsync(Tid, Oid);
        Assert.Equal(2, all.Count);
        Assert.Single(all, e => RenameEvidence.Matches(e, changed));
    }
}
