using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

/// <summary>
/// What the member pin and the bindings (D-456) rely on in <see cref="TableAdminRepository"/>, against real Table
/// Storage semantics: only the Azurite row exists, and it is skipped visibly when no emulator listens. Mocks cannot
/// show whether a typed merge writes a null column, or whether an upsert really drops columns.
/// </summary>
public class AdminRepositoryStorageTests
{
    private const string Tid = "cccccccc-0000-0000-0000-00000000000a";
    private const string Oid = "dddddddd-0000-0000-0000-00000000000a";
    private const string OtherOid = "dddddddd-0000-0000-0000-00000000000b";
    private const string Upn = "member@contoso.example";

    private sealed class Tables : IAsyncDisposable
    {
        private readonly Dictionary<string, TableClient> _clients = new();

        public static async Task<Tables> CreateAsync()
        {
            var tables = new Tables();
            var service = new TableServiceClient(RenameStores.EmulatorConnectionString);
            var prefix = "Ar" + Guid.NewGuid().ToString("N")[..12];
            foreach (var name in new[]
                     {
                         Constants.TableNames.GlobalAdmins, Constants.TableNames.TenantAdmins, Constants.TableNames.McpUsers,
                         Constants.TableNames.DelegatedAdmins, Constants.TableNames.TenantGroups,
                         Constants.TableNames.TenantGroupAssignments, Constants.TableNames.AdminIdentityBindings,
                     })
            {
                var client = service.GetTableClient(prefix + name);
                await client.CreateIfNotExistsAsync();
                tables._clients[name] = client;
            }
            return tables;
        }

        public TableClient this[string name] => _clients[name];

        public TableAdminRepository Repository() => new(name => _clients[name], NullLogger<TableAdminRepository>.Instance);

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients.Values)
                await client.DeleteAsync();
        }
    }

    [Theory, AzuriteStore]
    public async Task Adding_a_member_again_drops_the_pin_and_the_rename_stamps(string store)
    {
        _ = store;
        await using var tables = await Tables.CreateAsync();
        var repo = tables.Repository();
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
        await using var tables = await Tables.CreateAsync();
        var repo = tables.Repository();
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
        await using var tables = await Tables.CreateAsync();
        var repo = tables.Repository();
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
        await using var tables = await Tables.CreateAsync();
        var repo = tables.Repository();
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
        await using var tables = await Tables.CreateAsync();
        var repo = tables.Repository();

        Assert.True(await repo.TryAddIdentityBindingAsync(Upn, Tid, Oid, "operator@ops.example"));
        Assert.False(await repo.TryAddIdentityBindingAsync(Upn, "cccccccc-0000-0000-0000-00000000000b", null, "other@ops.example"));

        var binding = (await repo.GetIdentityBindingAsync(Upn))!;
        Assert.Equal((Tid, Oid, "operator@ops.example"), (binding.TenantId, binding.ObjectId, binding.BoundBy));
    }

    [Theory, AzuriteStore]
    public async Task Removing_a_platform_role_or_mcp_user_without_a_row_reports_it(string store)
    {
        _ = store;
        await using var tables = await Tables.CreateAsync();
        var repo = tables.Repository();
        await repo.AddGlobalAdminAsync(Upn, "operator@ops.example");
        await repo.AddMcpUserAsync(Upn, "operator@ops.example");

        Assert.True(await repo.RemoveGlobalAdminAsync(Upn));
        Assert.False(await repo.RemoveGlobalAdminAsync(Upn));
        Assert.True(await repo.RemoveMcpUserAsync(Upn));
        Assert.False(await repo.RemoveMcpUserAsync(Upn));
        Assert.False(await repo.SetMcpUserEnabledAsync(Upn, true));
    }
}
