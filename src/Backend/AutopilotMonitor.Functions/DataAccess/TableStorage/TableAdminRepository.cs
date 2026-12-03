using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;
using AutopilotMonitor.Functions.Security;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of IAdminRepository.
    /// Performs direct CRUD against GlobalAdmins and TenantAdmins tables.
    /// </summary>
    public class TableAdminRepository : IAdminRepository
    {
        private readonly TableClient _globalAdminsTableClient;
        private readonly TableClient _tenantAdminsTableClient;
        private readonly TableClient _mcpUsersTableClient;
        private readonly TableClient _delegatedAdminsTableClient;
        private readonly TableClient _tenantGroupsTableClient;
        private readonly TableClient _tenantGroupAssignmentsTableClient;
        private readonly TableClient _identityBindingsTableClient;
        private readonly ILogger<TableAdminRepository> _logger;

        public TableAdminRepository(
            TableStorageService storage,
            ILogger<TableAdminRepository> logger)
            : this(storage.GetTableClient, logger)
        {
        }

        /// <summary>Test seam: the storage-semantics tests map each table name to an emulator table of their own.</summary>
        internal TableAdminRepository(Func<string, TableClient> tables, ILogger<TableAdminRepository> logger)
        {
            _logger = logger;
            _globalAdminsTableClient = tables(Constants.TableNames.GlobalAdmins);
            _tenantAdminsTableClient = tables(Constants.TableNames.TenantAdmins);
            _mcpUsersTableClient = tables(Constants.TableNames.McpUsers);
            _delegatedAdminsTableClient = tables(Constants.TableNames.DelegatedAdmins);
            _tenantGroupsTableClient = tables(Constants.TableNames.TenantGroups);
            _tenantGroupAssignmentsTableClient = tables(Constants.TableNames.TenantGroupAssignments);
            _identityBindingsTableClient = tables(Constants.TableNames.AdminIdentityBindings);
        }

        // --- Global Admins ---

        public async Task<bool> IsGlobalAdminAsync(string upn)
        {
            // Delegate to the role resolver so the GlobalAdmin/GlobalReader distinction is enforced at the
            // repository contract too: an enabled row with Role=GlobalReader is NOT a Global Admin. (Resolving
            // this only in GlobalAdminService would leave a direct repo caller as a silent privilege-escalation
            // footgun — a GlobalReader row reading back as "admin".)
            return await GetGlobalRoleAsync(upn) == Constants.GlobalRoles.GlobalAdmin;
        }

        public async Task<string?> GetGlobalRoleAsync(string upn)
        {
            if (string.IsNullOrWhiteSpace(upn))
                return null;

            try
            {
                var normalizedUpn = upn.ToLowerInvariant();
                var entity = await _globalAdminsTableClient.GetEntityAsync<GlobalAdminEntity>(
                    GlobalAdminEntity.Partition, normalizedUpn);
                if (entity?.Value == null || !entity.Value.IsEnabled)
                    return null;

                // Empty/missing Role on an existing enabled row ⇒ GlobalAdmin (back-compat). An
                // unrecognized Role string is treated as no role (fail-closed) rather than silently
                // granting GlobalAdmin.
                var role = entity.Value.Role;
                if (string.IsNullOrWhiteSpace(role))
                    return Constants.GlobalRoles.GlobalAdmin;
                if (role == Constants.GlobalRoles.GlobalAdmin || role == Constants.GlobalRoles.GlobalReader)
                    return role;

                _logger.LogWarning("Unrecognized global Role '{Role}' for {Upn} — treating as no role", role, upn);
                return null;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resolving global role for {Upn}", upn);
                return null;
            }
        }

        public async Task<List<GlobalAdminEntry>> GetAllGlobalAdminsAsync()
        {
            var admins = new List<GlobalAdminEntry>();
            await foreach (var entity in _globalAdminsTableClient.QueryAsync<GlobalAdminEntity>(
                filter: $"PartitionKey eq '{GlobalAdminEntity.Partition}'"))
            {
                admins.Add(new GlobalAdminEntry
                {
                    Upn = entity.Upn,
                    IsEnabled = entity.IsEnabled,
                    AddedAt = entity.AddedDate,
                    AddedBy = entity.AddedBy,
                    Role = EffectiveGlobalRole(entity.Role)
                });
            }
            return admins;
        }

        public async Task<bool> AddGlobalAdminAsync(string upn, string addedBy, string role)
        {
            upn = upn.ToLowerInvariant();
            addedBy = addedBy.ToLowerInvariant();

            var entity = new GlobalAdminEntity
            {
                PartitionKey = GlobalAdminEntity.Partition,
                RowKey = upn,
                Upn = upn,
                IsEnabled = true,
                AddedDate = DateTime.UtcNow,
                AddedBy = addedBy,
                Role = role
            };

            try
            {
                // Conditional INSERT, never upsert: a merge onto an existing row would rewrite its Role (D-461).
                await _globalAdminsTableClient.AddEntityAsync(entity);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return false;
            }
        }

        public Task<string?> SetGlobalRoleAsync(string upn, string role)
            => OnGlobalAdminRowAsync(upn, async row =>
            {
                // Unchanged: no write, so the row keeps its ETag and the rename evidence naming it stays valid (D-458).
                if (EffectiveGlobalRole(row.Role) == role)
                    return true;
                // Only the Role column: a typed merge writes every property back, and a row written by hand without
                // AddedDate carries a DateTime the SDK refuses to send.
                await _globalAdminsTableClient.UpdateEntityAsync(
                    new TableEntity(row.PartitionKey, row.RowKey) { [nameof(GlobalAdminEntity.Role)] = role },
                    row.ETag, TableUpdateMode.Merge);
                return true;
            }, "SetGlobalRole");

        // Deleted as read: the role reported is the one deleted, never one a concurrent role change wrote in between.
        // A missing row is null, so removing a stale entry 404s instead of claiming a removal (after a UPN change the
        // role lives on under the new UPN, D-456).
        public Task<string?> RemoveGlobalAdminAsync(string upn)
            => OnGlobalAdminRowAsync(upn, async row =>
                (await _globalAdminsTableClient.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag)).Status != 404,
                "RemoveGlobalAdmin");

        /// <summary>
        /// Reads the UPN's platform role row and hands it to <paramref name="write"/>, which writes with the read ETag
        /// and answers false when the row went away meanwhile. A concurrent change runs the pass again on the fresh
        /// row (D-458). Returns the role the row carried as read (empty ⇒ GlobalAdmin), or null when there is no row;
        /// a row that keeps changing fails loudly.
        /// </summary>
        private async Task<string?> OnGlobalAdminRowAsync(string upn, Func<GlobalAdminEntity, Task<bool>> write, string operation)
        {
            upn = upn.ToLowerInvariant();
            string? roleAsRead = null;
            var found = true;
            var written = await TableCasRetry.RunAsync(async () =>
            {
                try
                {
                    var row = (await _globalAdminsTableClient.GetEntityAsync<GlobalAdminEntity>(GlobalAdminEntity.Partition, upn)).Value;
                    roleAsRead = EffectiveGlobalRole(row.Role);
                    if (await write(row))
                        return true;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    // No row, or it went away between the read and the write.
                }
                found = false;
                return false;
            }, operation, Constants.TableNames.GlobalAdmins, $"{GlobalAdminEntity.Partition}/{upn}", metrics: null, _logger);
            if (!written && found)
                throw new InvalidOperationException($"{operation} on {Constants.TableNames.GlobalAdmins} {upn} kept losing to concurrent writes; try again.");
            return written ? roleAsRead : null;
        }

        /// <summary>A stored empty Role predates the GlobalReader tier and means GlobalAdmin.</summary>
        private static string EffectiveGlobalRole(string? role)
            => string.IsNullOrWhiteSpace(role) ? Constants.GlobalRoles.GlobalAdmin : role;

        // --- MCP Users ---

        public async Task<McpUserEntry?> GetMcpUserAsync(string upn)
        {
            if (string.IsNullOrWhiteSpace(upn))
                return null;

            try
            {
                var normalizedUpn = upn.ToLowerInvariant();
                var result = await _mcpUsersTableClient.GetEntityAsync<McpUserEntity>(
                    McpUserEntity.Partition, normalizedUpn);
                var entity = result.Value;
                if (entity == null) return null;

                return new McpUserEntry
                {
                    Upn = entity.Upn,
                    IsEnabled = entity.IsEnabled,
                    AddedAt = entity.AddedDate,
                    AddedBy = entity.AddedBy,
                    UsagePlan = entity.UsagePlan
                };
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        public async Task<List<McpUserEntry>> GetAllMcpUsersAsync()
        {
            var users = new List<McpUserEntry>();
            await foreach (var entity in _mcpUsersTableClient.QueryAsync<McpUserEntity>(
                filter: $"PartitionKey eq '{McpUserEntity.Partition}'"))
            {
                users.Add(new McpUserEntry
                {
                    Upn = entity.Upn,
                    IsEnabled = entity.IsEnabled,
                    AddedAt = entity.AddedDate,
                    AddedBy = entity.AddedBy,
                    UsagePlan = entity.UsagePlan
                });
            }
            return users;
        }

        public async Task<bool> AddMcpUserAsync(string upn, string addedBy)
        {
            upn = upn.ToLowerInvariant();
            addedBy = addedBy.ToLowerInvariant();

            var entity = new McpUserEntity
            {
                PartitionKey = McpUserEntity.Partition,
                RowKey = upn,
                Upn = upn,
                IsEnabled = true,
                AddedDate = DateTime.UtcNow,
                AddedBy = addedBy
            };

            await _mcpUsersTableClient.UpsertEntityAsync(entity);
            return true;
        }

        public async Task<bool> RemoveMcpUserAsync(string upn)
        {
            upn = upn.ToLowerInvariant();
            var response = await _mcpUsersTableClient.DeleteEntityAsync(McpUserEntity.Partition, upn);
            return response.Status != 404;
        }

        public Task<bool> SetMcpUserEnabledAsync(string upn, bool isEnabled)
            => UpdateExistingAsync<McpUserEntity>(_mcpUsersTableClient, Constants.TableNames.McpUsers,
                McpUserEntity.Partition, upn.ToLowerInvariant(), entity => entity.IsEnabled = isEnabled, "SetMcpUserEnabled");

        // Replace, not merge: back to the inherited plan is a null UsagePlan, and a merge never writes a null column, so it
        // would keep the old plan.
        public Task<bool> SetMcpUserUsagePlanAsync(string upn, string? usagePlan)
            => UpdateExistingAsync<McpUserEntity>(_mcpUsersTableClient, Constants.TableNames.McpUsers,
                McpUserEntity.Partition, upn.ToLowerInvariant(), entity => entity.UsagePlan = usagePlan, "SetMcpUserUsagePlan",
                TableUpdateMode.Replace);

        // --- Delegated Admins (scoped-global / "MSP mode") ---

        public async Task<List<DelegatedAdminEntry>> GetAllDelegatedAdminsAsync()
        {
            // Full-table scan: the management UI lists every grant. The DelegatedAdmins table holds only
            // admin assignment rows (one per admin×managed-tenant), so this is small and off the hot path.
            var entries = new List<DelegatedAdminEntry>();
            await foreach (var entity in _delegatedAdminsTableClient.QueryAsync<DelegatedAdminEntity>())
            {
                entries.Add(MapToDelegatedEntry(entity));
            }
            return entries;
        }

        public async Task<List<DelegatedAdminEntry>> GetDelegatedTenantsAsync(string upn)
        {
            var entries = new List<DelegatedAdminEntry>();
            if (string.IsNullOrWhiteSpace(upn))
                return entries;

            var normalizedUpn = upn.ToLowerInvariant();
            // Typed predicate overload builds the OData filter safely (escapes quotes) — no string interpolation.
            await foreach (var entity in _delegatedAdminsTableClient.QueryAsync<DelegatedAdminEntity>(
                e => e.PartitionKey == normalizedUpn))
            {
                entries.Add(MapToDelegatedEntry(entity));
            }
            return entries;
        }

        public async Task<List<DelegatedAdminEntry>> GetDelegatedAssigneesAsync(string tenantId)
        {
            var entries = new List<DelegatedAdminEntry>();
            if (string.IsNullOrWhiteSpace(tenantId))
                return entries;

            // Cross-partition scan on RowKey — admin-UI path, not the hot auth path.
            // Typed predicate overload builds the OData filter safely (escapes quotes) — no string interpolation.
            var normalizedTenantId = tenantId.ToLowerInvariant();
            await foreach (var entity in _delegatedAdminsTableClient.QueryAsync<DelegatedAdminEntity>(
                e => e.RowKey == normalizedTenantId))
            {
                entries.Add(MapToDelegatedEntry(entity));
            }
            return entries;
        }

        public async Task<bool> UpsertDelegatedAdminAsync(
            string upn, string tenantId, string role, string status, string source, string grantedBy)
        {
            upn = upn.ToLowerInvariant();
            tenantId = tenantId.ToLowerInvariant();
            grantedBy = grantedBy.ToLowerInvariant();

            var entity = new DelegatedAdminEntity
            {
                PartitionKey = upn,
                RowKey = tenantId,
                Upn = upn,
                TenantId = tenantId,
                Role = role,
                IsEnabled = true,
                Status = status,
                Source = source,
                GrantedDate = DateTime.UtcNow,
                GrantedBy = grantedBy
            };

            await _delegatedAdminsTableClient.UpsertEntityAsync(entity);
            return true;
        }

        public Task<bool> SetDelegatedAdminEnabledAsync(string upn, string tenantId, bool isEnabled)
            => UpdateExistingAsync<DelegatedAdminEntity>(_delegatedAdminsTableClient, Constants.TableNames.DelegatedAdmins,
                upn.ToLowerInvariant(), tenantId.ToLowerInvariant(), entity => entity.IsEnabled = isEnabled, "SetDelegatedAdminEnabled");

        public async Task<bool> RemoveDelegatedAdminAsync(string upn, string tenantId)
        {
            upn = upn.ToLowerInvariant();
            tenantId = tenantId.ToLowerInvariant();
            // DeleteEntityAsync is idempotent: a missing row does NOT throw, it returns the 404
            // response. Report whether a row was actually deleted so the revoke endpoint can 404 a
            // typo instead of writing a false "access removed" audit entry.
            var response = await _delegatedAdminsTableClient.DeleteEntityAsync(upn, tenantId);
            return response.Status != 404;
        }

        // --- Tenant Groups (app-internal tenant bundles for delegated admins / "MSP mode") ---

        public async Task<string> CreateTenantGroupAsync(string name, string createdBy)
        {
            var groupId = Guid.NewGuid().ToString("N");
            var entity = new TenantGroupEntity
            {
                PartitionKey = groupId,
                RowKey = TenantGroupEntity.MetaRowKey,
                Name = name?.Trim() ?? string.Empty,
                CreatedBy = createdBy?.ToLowerInvariant() ?? string.Empty,
                CreatedDate = DateTime.UtcNow
            };
            // Fresh GUID partition — AddEntity (not Upsert) so a (vanishingly unlikely) collision fails loud.
            await _tenantGroupsTableClient.AddEntityAsync(entity);
            return groupId;
        }

        public async Task EnsureOwnedTenantGroupAsync(string groupId, string name, string ownerTenantId)
        {
            try
            {
                await _tenantGroupsTableClient.GetEntityAsync<TenantGroupEntity>(groupId, TenantGroupEntity.MetaRowKey);
                return; // exists — never overwrite a name or flags an operator may have edited
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
            }

            try
            {
                await _tenantGroupsTableClient.AddEntityAsync(new TenantGroupEntity
                {
                    PartitionKey = groupId,
                    RowKey = TenantGroupEntity.MetaRowKey,
                    Name = name?.Trim() ?? string.Empty,
                    CreatedBy = "self-service",
                    CreatedDate = DateTime.UtcNow,
                    OwnerTenantId = ownerTenantId.ToLowerInvariant(),
                });
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                // Two accepts raced on the first customer — the other one created it.
            }
        }

        public async Task<List<string>> GetGroupIdsContainingTenantAsync(string tenantId)
        {
            var groupIds = new List<string>();
            if (string.IsNullOrWhiteSpace(tenantId))
                return groupIds;

            // Cross-partition scan on RowKey (== tenantId membership rows) — the managed tenant's "who manages
            // me" view, not the hot auth path. Typed predicate overload escapes safely.
            var normalizedTenantId = tenantId.ToLowerInvariant();
            await foreach (var entity in _tenantGroupsTableClient.QueryAsync<TenantGroupEntity>(
                e => e.RowKey == normalizedTenantId))
            {
                if (!groupIds.Contains(entity.PartitionKey, StringComparer.Ordinal))
                    groupIds.Add(entity.PartitionKey);
            }
            return groupIds;
        }

        public async Task<bool> UpdateTenantGroupAsync(string groupId, string? name, string? customerLabel)
        {
            if (string.IsNullOrWhiteSpace(groupId))
                return false;

            try
            {
                var result = await _tenantGroupsTableClient.GetEntityAsync<TenantGroupEntity>(
                    groupId, TenantGroupEntity.MetaRowKey);
                var entity = result.Value;
                if (entity == null) return false;

                if (name != null)
                    entity.Name = name.Trim();
                if (customerLabel != null)
                    entity.CustomerLabel = customerLabel.Trim();
                await _tenantGroupsTableClient.UpdateEntityAsync(entity, ETag.All);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return false;
            }
        }

        public async Task<bool> DeleteTenantGroupAsync(string groupId)
        {
            if (string.IsNullOrWhiteSpace(groupId))
                return false;

            // Delete every row in the group's partition (meta + membership rows).
            // Typed predicate overload builds the OData filter safely (escapes quotes) — no string interpolation.
            await foreach (var entity in _tenantGroupsTableClient.QueryAsync<TenantGroupEntity>(
                e => e.PartitionKey == groupId))
            {
                await DeleteIfPresentAsync(_tenantGroupsTableClient, entity.PartitionKey, entity.RowKey);
            }

            // Cascade: remove every UPN assignment to this group (cross-partition RowKey scan).
            await foreach (var assignment in _tenantGroupAssignmentsTableClient.QueryAsync<TenantGroupAssignmentEntity>(
                e => e.RowKey == groupId))
            {
                await DeleteIfPresentAsync(_tenantGroupAssignmentsTableClient, assignment.PartitionKey, assignment.RowKey);
            }

            return true;
        }

        public async Task<List<TenantGroup>> GetAllTenantGroupsAsync()
        {
            // Full-table scan: the management UI lists every group. Both tables hold only admin-scale
            // rows (a handful of groups × their tenants/assignees), so this is small and off the hot path.
            var byId = new Dictionary<string, TenantGroup>(StringComparer.Ordinal);
            // A group EXISTS only if its meta row is present. A partition with only membership rows is an
            // anomaly (e.g. a partial write), NOT a group — never surface it as a blank/name-less group.
            var metaBacked = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var entity in _tenantGroupsTableClient.QueryAsync<TenantGroupEntity>())
            {
                if (ApplyRowToGroup(byId, entity))
                    metaBacked.Add(entity.PartitionKey);
            }

            // Assignees (separate table; management path only).
            await foreach (var assignment in _tenantGroupAssignmentsTableClient.QueryAsync<TenantGroupAssignmentEntity>())
            {
                if (byId.TryGetValue(assignment.RowKey, out var group))
                {
                    group.Assignees.Add(MapToGroupAssignment(assignment));
                    group.AssigneeCount++;
                }
            }

            var result = new List<TenantGroup>();
            foreach (var group in byId.Values)
            {
                if (metaBacked.Contains(group.GroupId))
                    result.Add(group);
            }
            return result;
        }

        public async Task<TenantGroup?> GetTenantGroupAsync(string groupId)
        {
            if (string.IsNullOrWhiteSpace(groupId))
                return null;

            var byId = new Dictionary<string, TenantGroup>(StringComparer.Ordinal);
            var metaBacked = false;
            await foreach (var entity in _tenantGroupsTableClient.QueryAsync<TenantGroupEntity>(
                e => e.PartitionKey == groupId))
            {
                if (ApplyRowToGroup(byId, entity))
                    metaBacked = true;
            }

            // No meta row ⇒ the group does not exist (a stray membership row is not a group).
            if (!metaBacked || !byId.TryGetValue(groupId, out var group))
                return null;

            await foreach (var assignment in _tenantGroupAssignmentsTableClient.QueryAsync<TenantGroupAssignmentEntity>(
                e => e.RowKey == groupId))
            {
                group.Assignees.Add(MapToGroupAssignment(assignment));
                group.AssigneeCount++;
            }

            return group;
        }

        public async Task<bool> AddTenantToGroupAsync(string groupId, string tenantId)
        {
            if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(tenantId))
                return false;

            tenantId = tenantId.ToLowerInvariant();
            // Defensive: a tenantId must never collide with the reserved meta RowKey (tenant IDs are GUIDs).
            if (tenantId == TenantGroupEntity.MetaRowKey)
                return false;

            var entity = new TenantGroupEntity
            {
                PartitionKey = groupId,
                RowKey = tenantId,
                TenantId = tenantId
            };
            await _tenantGroupsTableClient.UpsertEntityAsync(entity);
            return true;
        }

        public async Task<bool> RemoveTenantFromGroupAsync(string groupId, string tenantId)
        {
            if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(tenantId))
                return false;

            tenantId = tenantId.ToLowerInvariant();
            await DeleteIfPresentAsync(_tenantGroupsTableClient, groupId, tenantId);
            return true;
        }

        public async Task<List<string>> GetGroupTenantsAsync(string groupId)
        {
            var tenants = new List<string>();
            if (string.IsNullOrWhiteSpace(groupId))
                return tenants;

            // HOT PATH (scope resolution): PartitionKey scan, skip the meta row. A group only "exists" if
            // its meta row is present — a partition with only membership rows (partial delete / bad data) must
            // NOT grant scope. Mirrors the meta-backed invariant in GetTenantGroupAsync so auth and the
            // management reads agree on what a group is.
            var metaBacked = false;
            await foreach (var entity in _tenantGroupsTableClient.QueryAsync<TenantGroupEntity>(
                e => e.PartitionKey == groupId))
            {
                if (entity.RowKey == TenantGroupEntity.MetaRowKey)
                    metaBacked = true;
                else
                    tenants.Add(entity.RowKey);
            }
            return metaBacked ? tenants : new List<string>();
        }

        public async Task<TenantGroupMembership?> GetGroupMembershipAsync(string groupId)
        {
            if (string.IsNullOrWhiteSpace(groupId))
                return null;

            // HOT PATH (scope resolution): the same single PartitionKey scan as GetGroupTenantsAsync, but it
            // also lifts the meta-row flags the scope depends on. Same meta-backed invariant: no meta row ⇒
            // no group ⇒ null (never scope from stray membership rows).
            var membership = new TenantGroupMembership { GroupId = groupId };
            var metaBacked = false;
            await foreach (var entity in _tenantGroupsTableClient.QueryAsync<TenantGroupEntity>(
                e => e.PartitionKey == groupId))
            {
                if (entity.RowKey == TenantGroupEntity.MetaRowKey)
                {
                    metaBacked = true;
                }
                else
                {
                    membership.TenantIds.Add(entity.RowKey);
                }
            }
            return metaBacked ? membership : null;
        }

        public async Task<bool> AssignGroupAsync(string upn, string groupId, string role, bool isEnabled, string assignedBy)
        {
            if (string.IsNullOrWhiteSpace(upn) || string.IsNullOrWhiteSpace(groupId))
                return false;

            upn = upn.ToLowerInvariant();
            assignedBy = assignedBy?.ToLowerInvariant() ?? string.Empty;

            var entity = new TenantGroupAssignmentEntity
            {
                PartitionKey = upn,
                RowKey = groupId,
                Upn = upn,
                GroupId = groupId,
                Role = role,
                IsEnabled = isEnabled,
                AssignedBy = assignedBy,
                AssignedDate = DateTime.UtcNow
            };
            await _tenantGroupAssignmentsTableClient.UpsertEntityAsync(entity);
            return true;
        }

        public async Task<bool> UnassignGroupAsync(string upn, string groupId)
        {
            if (string.IsNullOrWhiteSpace(upn) || string.IsNullOrWhiteSpace(groupId))
                return false;

            upn = upn.ToLowerInvariant();
            await DeleteIfPresentAsync(_tenantGroupAssignmentsTableClient, upn, groupId);
            return true;
        }

        public async Task<List<TenantGroupAssignment>> GetGroupAssignmentsForUpnAsync(string upn)
        {
            var entries = new List<TenantGroupAssignment>();
            if (string.IsNullOrWhiteSpace(upn))
                return entries;

            var normalizedUpn = upn.ToLowerInvariant();
            // HOT PATH (scope resolution): PartitionKey point-scan.
            await foreach (var entity in _tenantGroupAssignmentsTableClient.QueryAsync<TenantGroupAssignmentEntity>(
                e => e.PartitionKey == normalizedUpn))
            {
                entries.Add(MapToGroupAssignment(entity));
            }
            return entries;
        }

        public async Task<List<TenantGroupAssignment>> GetGroupAssigneesAsync(string groupId)
        {
            var entries = new List<TenantGroupAssignment>();
            if (string.IsNullOrWhiteSpace(groupId))
                return entries;

            // Cross-partition scan on RowKey — admin-UI path, not the hot auth path.
            await foreach (var entity in _tenantGroupAssignmentsTableClient.QueryAsync<TenantGroupAssignmentEntity>(
                e => e.RowKey == groupId))
            {
                entries.Add(MapToGroupAssignment(entity));
            }
            return entries;
        }

        // --- Admin identity bindings ---

        public async Task<AdminIdentityBinding?> GetIdentityBindingAsync(string upn)
        {
            if (string.IsNullOrWhiteSpace(upn))
                return null;

            try
            {
                var result = await _identityBindingsTableClient.GetEntityAsync<AdminIdentityBindingEntity>(
                    AdminIdentityBindingEntity.Partition, upn.ToLowerInvariant());
                return result.Value == null ? null : MapToBinding(result.Value);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            // Any other storage failure propagates: the callers treat "unknown binding" as no role, so a
            // swallowed error here would only turn an outage into a silent, confusing 403.
        }

        public async Task<List<AdminIdentityBinding>> GetAllIdentityBindingsAsync()
        {
            var bindings = new List<AdminIdentityBinding>();
            await foreach (var entity in _identityBindingsTableClient.QueryAsync<AdminIdentityBindingEntity>(
                filter: $"PartitionKey eq '{AdminIdentityBindingEntity.Partition}'"))
            {
                bindings.Add(MapToBinding(entity));
            }
            return bindings;
        }

        public async Task<List<AdminIdentityBinding>> GetIdentityBindingsByHomeTenantAsync(string homeTenantId)
        {
            var bindings = new List<AdminIdentityBinding>();
            if (string.IsNullOrWhiteSpace(homeTenantId))
                return bindings;

            // Single partition ("Bindings") + TenantId property filter: admin-scale rows, no cross-partition scan.
            await foreach (var entity in _identityBindingsTableClient.QueryAsync<AdminIdentityBindingEntity>(
                filter: $"PartitionKey eq '{AdminIdentityBindingEntity.Partition}' and TenantId eq '{ODataSanitizer.EscapeValue(homeTenantId.ToLowerInvariant())}'"))
            {
                bindings.Add(MapToBinding(entity));
            }
            return bindings;
        }

        public async Task<bool> UpsertIdentityBindingAsync(string upn, string tenantId, string? objectId, string boundBy)
        {
            // Replace (not merge): a rebind must drop a previously pinned object id, never inherit it.
            await _identityBindingsTableClient.UpsertEntityAsync(NewBindingEntity(upn, tenantId, objectId, boundBy), TableUpdateMode.Replace);
            return true;
        }

        public async Task<bool> TryAddIdentityBindingAsync(string upn, string tenantId, string? objectId, string boundBy)
        {
            try
            {
                await _identityBindingsTableClient.AddEntityAsync(NewBindingEntity(upn, tenantId, objectId, boundBy));
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return false;
            }
        }

        private static AdminIdentityBindingEntity NewBindingEntity(string upn, string tenantId, string? objectId, string boundBy)
        {
            var now = DateTime.UtcNow;
            var pinned = !string.IsNullOrWhiteSpace(objectId);
            return new AdminIdentityBindingEntity
            {
                PartitionKey = AdminIdentityBindingEntity.Partition,
                RowKey = upn.ToLowerInvariant(),
                Upn = upn.ToLowerInvariant(),
                TenantId = tenantId.ToLowerInvariant(),
                ObjectId = pinned ? objectId!.ToLowerInvariant() : string.Empty,
                BoundBy = boundBy?.ToLowerInvariant() ?? string.Empty,
                BoundDate = now,
                ObjectIdPinnedDate = pinned ? now : null
            };
        }

        public Task<AdminIdentityBinding?> TryPinIdentityObjectIdAsync(string upn, string tenantId, string objectId)
            => TryPinAsync(upn, tenantId, objectId, tokenIssuedAtUtc: null);

        public Task<AdminIdentityBinding?> TryPinOnSignInAsync(string upn, string tenantId, string objectId, DateTime tokenIssuedAtUtc)
            => TryPinAsync(upn, tenantId, objectId, tokenIssuedAtUtc);

        private async Task<AdminIdentityBinding?> TryPinAsync(string upn, string tenantId, string objectId, DateTime? tokenIssuedAtUtc)
        {
            upn = upn.ToLowerInvariant();
            AdminIdentityBinding? stored = null;
            try
            {
                // ETag-conditional, and a write that lands in between (a page's parallel first requests, a grant's stamp, a
                // rebind) runs the pass again on the row as it now stands: the answer always judges the stored row, and a
                // competing pin is returned for the caller to compare, never overwritten.
                await TableCasRetry.RunAsync(async () =>
                {
                    var entity = (await _identityBindingsTableClient.GetEntityAsync<AdminIdentityBindingEntity>(
                        AdminIdentityBindingEntity.Partition, upn)).Value;
                    stored = MapToBinding(entity);

                    // Pin only onto an unpinned binding homed in the caller's tenant; anything else is returned untouched so
                    // the caller's verdict (mismatch) is based on what is actually stored. A person's token must also follow
                    // the row as read here (D-462): the write below is conditional on exactly that row.
                    if (!string.IsNullOrEmpty(entity.ObjectId)
                        || !string.Equals(entity.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                        || (tokenIssuedAtUtc.HasValue && !TokenFreshness.IssuedAfter(tokenIssuedAtUtc, entity.Timestamp)))
                        return false;

                    entity.ObjectId = objectId.ToLowerInvariant();
                    entity.ObjectIdPinnedDate = DateTime.UtcNow;
                    await _identityBindingsTableClient.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
                    stored = MapToBinding(entity);
                    return true;
                }, "PinIdentityObjectId", Constants.TableNames.AdminIdentityBindings,
                    $"{AdminIdentityBindingEntity.Partition}/{upn}", metrics: null, _logger);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // No binding, or it went away between the read and the write (the release of its last row).
                return null;
            }
            // When the retries ran out, the row as last read: unpinned, so the caller pins nothing.
            return stored;
        }

        // --- A binding lives exactly as long as its UPN holds a cross-tenant row (D-458) ---

        public async Task<bool> TouchIdentityBindingAsync(string upn)
        {
            var touch = new TableEntity(AdminIdentityBindingEntity.Partition, upn.ToLowerInvariant())
            {
                [nameof(AdminIdentityBindingEntity.LastGrantedAt)] = DateTime.UtcNow,
            };
            try
            {
                // If-Match * on a merge: update whatever version is stored, never create one.
                await _identityBindingsTableClient.UpdateEntityAsync(touch, ETag.All, TableUpdateMode.Merge);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return false;
            }
        }

        public async Task<IReadOnlyList<string>> GetCrossTenantRowTablesAsync(string upn)
        {
            upn = upn.ToLowerInvariant();
            var tables = new List<string>();
            if (await RowExistsAsync(_globalAdminsTableClient, GlobalAdminEntity.Partition, upn))
                tables.Add(Constants.TableNames.GlobalAdmins);
            if (await RowExistsAsync(_mcpUsersTableClient, McpUserEntity.Partition, upn))
                tables.Add(Constants.TableNames.McpUsers);
            if (await PartitionHasRowsAsync(_delegatedAdminsTableClient, upn))
                tables.Add(Constants.TableNames.DelegatedAdmins);
            if (await PartitionHasRowsAsync(_tenantGroupAssignmentsTableClient, upn))
                tables.Add(Constants.TableNames.TenantGroupAssignments);
            return tables;
        }

        public async Task<bool> RemoveIdentityBindingIfUnusedAsync(string upn, DateTimeOffset? writtenBefore)
        {
            upn = upn.ToLowerInvariant();
            var read = await _identityBindingsTableClient.GetEntityIfExistsAsync<TableEntity>(AdminIdentityBindingEntity.Partition, upn);
            if (!read.HasValue || read.Value == null)
                return false;
            var binding = read.Value;
            if (writtenBefore.HasValue && (binding.Timestamp is not { } written || written >= writtenBefore.Value))
                return false;
            if ((await GetCrossTenantRowTablesAsync(upn)).Count > 0)
                return false;
            return await DeleteIfUnchangedAsync(_identityBindingsTableClient, binding);
        }

        public async Task<IReadOnlyList<string>> RemoveRowsWithoutBindingAsync(DateTimeOffset writtenBefore)
        {
            var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var binding in _identityBindingsTableClient.QueryAsync<TableEntity>(
                TableClient.CreateQueryFilter($"PartitionKey eq {AdminIdentityBindingEntity.Partition}"), select: new[] { "RowKey" }))
            {
                bound.Add(binding.RowKey);
            }

            // The UPN is the row key in the two single-partition tables (only their role partition is read, nothing else in
            // them is ever touched) and the partition key in the two others.
            var tables = new (TableClient Client, string Name, string? Partition, Func<TableEntity, string> UpnOf)[]
            {
                (_globalAdminsTableClient, Constants.TableNames.GlobalAdmins, GlobalAdminEntity.Partition, row => row.RowKey),
                (_mcpUsersTableClient, Constants.TableNames.McpUsers, McpUserEntity.Partition, row => row.RowKey),
                (_delegatedAdminsTableClient, Constants.TableNames.DelegatedAdmins, null, row => row.PartitionKey),
                (_tenantGroupAssignmentsTableClient, Constants.TableNames.TenantGroupAssignments, null, row => row.PartitionKey),
            };
            var removed = new List<string>();
            foreach (var (client, name, partition, upnOf) in tables)
            {
                var filter = partition == null ? null : TableClient.CreateQueryFilter($"PartitionKey eq {partition}");
                await foreach (var row in client.QueryAsync<TableEntity>(filter, select: new[] { "PartitionKey", "RowKey", "Timestamp" }))
                {
                    if (bound.Contains(upnOf(row)) || row.Timestamp is not { } written || written >= writtenBefore)
                        continue;
                    if (await DeleteIfUnchangedAsync(client, row))
                        removed.Add($"{name} {row.PartitionKey}/{row.RowKey}");
                }
            }
            return removed;
        }

        private static AdminIdentityBinding MapToBinding(AdminIdentityBindingEntity entity)
        {
            return new AdminIdentityBinding
            {
                // The row key is what every lookup uses; the Upn column is only its copy.
                Upn = string.IsNullOrEmpty(entity.RowKey) ? entity.Upn : entity.RowKey,
                TenantId = entity.TenantId,
                ObjectId = entity.ObjectId ?? string.Empty,
                BoundBy = entity.BoundBy,
                BoundAt = entity.BoundDate,
                ObjectIdPinnedAt = entity.ObjectIdPinnedDate,
                WrittenAt = entity.Timestamp
            };
        }

        // --- Tenant Members ---

        public async Task<List<TenantMember>> GetTenantMembersAsync(string tenantId)
        {
            tenantId = tenantId.ToLowerInvariant();
            var members = new List<TenantMember>();

            await foreach (var entity in _tenantAdminsTableClient.QueryAsync<TenantAdminEntity>(
                filter: $"PartitionKey eq '{tenantId}'"))
            {
                members.Add(MapToTenantMember(entity));
            }

            return members;
        }

        public async Task<bool> AddTenantMemberAsync(string tenantId, string upn, string addedBy, string role, bool canManageBootstrapTokens = false)
        {
            // Replace, not merge: adding a member again is how an admin re-binds the entry to the account that
            // now holds the UPN, so the pinned object id and the rename stamps must go (a merge keeps every
            // column the new entity leaves null, D-456).
            await _tenantAdminsTableClient.UpsertEntityAsync(
                NewMemberEntity(tenantId, upn, addedBy, role, canManageBootstrapTokens), TableUpdateMode.Replace);
            return true;
        }

        public async Task<bool> TryAddTenantMemberAsync(string tenantId, string upn, string addedBy, string role)
        {
            try
            {
                // Conditional INSERT, never upsert: a row the tenant already holds for this UPN
                // (disabled, demoted) stays as the tenant set it, and two first-admin writers for
                // the same UPN cannot both land.
                await _tenantAdminsTableClient.AddEntityAsync(NewMemberEntity(tenantId, upn, addedBy, role, canManageBootstrapTokens: false));
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                return false;
            }
        }

        private static TenantAdminEntity NewMemberEntity(string tenantId, string upn, string addedBy, string role, bool canManageBootstrapTokens)
        {
            tenantId = tenantId.ToLowerInvariant();
            upn = upn.ToLowerInvariant();

            return new TenantAdminEntity
            {
                PartitionKey = tenantId,
                RowKey = upn,
                TenantId = tenantId,
                Upn = upn,
                IsEnabled = true,
                AddedDate = DateTime.UtcNow,
                AddedBy = addedBy.ToLowerInvariant(),
                Role = role,
                CanManageBootstrapTokens = canManageBootstrapTokens
            };
        }

        public async Task<bool> RemoveTenantMemberAsync(string tenantId, string upn)
        {
            tenantId = tenantId.ToLowerInvariant();
            upn = upn.ToLowerInvariant();
            // A missing row does NOT throw, DeleteEntityAsync returns the 404 response (see
            // RemoveDelegatedAdminAsync): report it, so removing a non-member 404s instead of auditing.
            var response = await _tenantAdminsTableClient.DeleteEntityAsync(tenantId, upn);
            return response.Status != 404;
        }

        public Task<bool> UpdateMemberPermissionsAsync(string tenantId, string upn, string role, bool canManageBootstrapTokens)
            => UpdateExistingAsync<TenantAdminEntity>(_tenantAdminsTableClient, Constants.TableNames.TenantAdmins,
                tenantId.ToLowerInvariant(), upn.ToLowerInvariant(), entity =>
                {
                    entity.Role = role;
                    entity.CanManageBootstrapTokens = canManageBootstrapTokens;
                }, "UpdateMemberPermissions");

        public Task<bool> SetTenantMemberEnabledAsync(string tenantId, string upn, bool isEnabled)
            => UpdateExistingAsync<TenantAdminEntity>(_tenantAdminsTableClient, Constants.TableNames.TenantAdmins,
                tenantId.ToLowerInvariant(), upn.ToLowerInvariant(), entity => entity.IsEnabled = isEnabled, "SetTenantMemberEnabled");

        public async Task<TenantMember?> GetTenantMemberAsync(string tenantId, string upn)
        {
            tenantId = tenantId.ToLowerInvariant();
            upn = upn.ToLowerInvariant();

            try
            {
                var result = await _tenantAdminsTableClient.GetEntityAsync<TenantAdminEntity>(tenantId, upn);
                var entity = result.Value;
                if (entity == null) return null;
                return MapToTenantMember(entity);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting tenant member {Upn} for tenant {TenantId}", upn, tenantId);
                return null;
            }
        }

        public async Task<TenantMember?> TryPinTenantMemberObjectIdAsync(string tenantId, string upn, string objectId)
        {
            tenantId = tenantId.ToLowerInvariant();
            upn = upn.ToLowerInvariant();
            try
            {
                var entity = (await _tenantAdminsTableClient.GetEntityAsync<TenantAdminEntity>(tenantId, upn)).Value;
                if (entity == null)
                    return null;
                if (!string.IsNullOrEmpty(entity.ObjectId))
                    return MapToTenantMember(entity);

                entity.ObjectId = objectId.ToLowerInvariant();
                entity.ObjectIdPinnedDate = DateTime.UtcNow;
                // ETag-conditional: a concurrent pin (412) wins and the caller compares against it.
                await _tenantAdminsTableClient.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Merge);
                return MapToTenantMember(entity);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
                // Expected when a page's parallel first requests race to pin; a pin of another account is
                // reported by the caller (MemberEntryBoundToOtherAccount), not here.
                _logger.LogInformation("[MemberPin] Concurrent object-id pin for {Upn} in tenant {TenantId}: re-reading the stored row", upn, tenantId);
                return await GetTenantMemberAsync(tenantId, upn);
            }
        }

        // --- Helpers ---

        private static DelegatedAdminEntry MapToDelegatedEntry(DelegatedAdminEntity entity)
        {
            return new DelegatedAdminEntry
            {
                Upn = entity.Upn,
                TenantId = entity.TenantId,
                Role = entity.Role,
                IsEnabled = entity.IsEnabled,
                Status = entity.Status,
                Source = entity.Source,
                GrantedAt = entity.GrantedDate,
                GrantedBy = entity.GrantedBy
            };
        }

        /// <summary>
        /// Folds a TenantGroups row (meta or membership) into the accumulating DTO for its partition.
        /// Returns true if the row was the meta row (proof the group exists).
        /// </summary>
        private static bool ApplyRowToGroup(Dictionary<string, TenantGroup> byId, TenantGroupEntity entity)
        {
            if (!byId.TryGetValue(entity.PartitionKey, out var group))
            {
                group = new TenantGroup { GroupId = entity.PartitionKey };
                byId[entity.PartitionKey] = group;
            }

            if (entity.RowKey == TenantGroupEntity.MetaRowKey)
            {
                group.Name = entity.Name;
                group.CreatedBy = entity.CreatedBy;
                group.CreatedAt = entity.CreatedDate ?? default;
                group.OwnerTenantId = string.IsNullOrEmpty(entity.OwnerTenantId) ? null : entity.OwnerTenantId;
                group.CustomerLabel = string.IsNullOrEmpty(entity.CustomerLabel) ? null : entity.CustomerLabel;
                return true;
            }

            group.TenantIds.Add(entity.RowKey);
            return false;
        }

        private static TenantGroupAssignment MapToGroupAssignment(TenantGroupAssignmentEntity entity)
        {
            return new TenantGroupAssignment
            {
                Upn = entity.Upn,
                GroupId = entity.GroupId,
                Role = entity.Role,
                IsEnabled = entity.IsEnabled,
                AssignedBy = entity.AssignedBy,
                AssignedAt = entity.AssignedDate
            };
        }

        /// <summary>
        /// Read-modify-write of one typed row, conditional on the ETag it was read with: a concurrent write (the member added
        /// again, a pin, another admin's edit) makes this one read again and apply its change to the fresh row instead of
        /// overwriting it (D-458). False when the row does not exist; a row that keeps changing fails loudly.
        /// </summary>
        private async Task<bool> UpdateExistingAsync<T>(TableClient table, string tableName, string partitionKey, string rowKey,
            Action<T> change, string operation, TableUpdateMode mode = TableUpdateMode.Merge) where T : class, ITableEntity, new()
        {
            var found = true;
            var written = await TableCasRetry.RunAsync(async () =>
            {
                try
                {
                    var entity = (await table.GetEntityAsync<T>(partitionKey, rowKey)).Value;
                    change(entity);
                    await table.UpdateEntityAsync(entity, entity.ETag, mode);
                    return true;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    found = false;
                    return false;
                }
            }, operation, tableName, $"{partitionKey}/{rowKey}", metrics: null, _logger);
            if (!written && found)
                throw new InvalidOperationException($"{operation} on {tableName} {partitionKey}/{rowKey} kept losing to concurrent writes; try again.");
            return written;
        }

        private static async Task<bool> RowExistsAsync(TableClient client, string partitionKey, string rowKey)
            => (await client.GetEntityIfExistsAsync<TableEntity>(partitionKey, rowKey, select: new[] { "PartitionKey" })).HasValue;

        private static async Task<bool> PartitionHasRowsAsync(TableClient client, string partitionKey)
        {
            await foreach (var _ in client.QueryAsync<TableEntity>(
                TableClient.CreateQueryFilter($"PartitionKey eq {partitionKey}"), maxPerPage: 1, select: new[] { "PartitionKey" }))
            {
                return true;
            }
            return false;
        }

        /// <summary>Deletes the row as read: false when it changed or went away meanwhile.</summary>
        private static async Task<bool> DeleteIfUnchangedAsync(TableClient client, TableEntity row)
        {
            try
            {
                // A missing row answers 404 without throwing; a changed one throws 412.
                var response = await client.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag);
                return response.Status != 404;
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                return false;
            }
        }

        /// <summary>Deletes a row, tolerating a concurrent delete (404) so cascade/cleanup stays idempotent.</summary>
        private static async Task DeleteIfPresentAsync(TableClient client, string partitionKey, string rowKey)
        {
            try
            {
                await client.DeleteEntityAsync(partitionKey, rowKey, ETag.All);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // Already gone — idempotent.
            }
        }

        private static TenantMember MapToTenantMember(TenantAdminEntity entity)
        {
            return new TenantMember
            {
                Upn = entity.Upn,
                TenantId = entity.TenantId,
                Role = entity.Role ?? Constants.TenantRoles.Admin,
                IsEnabled = entity.IsEnabled,
                CanManageBootstrapTokens = entity.CanManageBootstrapTokens,
                AddedAt = entity.AddedDate,
                AddedBy = entity.AddedBy,
                ObjectId = string.IsNullOrEmpty(entity.ObjectId) ? null : entity.ObjectId
            };
        }

    }
}
