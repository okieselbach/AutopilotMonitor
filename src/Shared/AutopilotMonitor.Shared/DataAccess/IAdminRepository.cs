using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AutopilotMonitor.Shared.DataAccess
{
    /// <summary>
    /// Repository for admin and tenant member management.
    /// Covers: GlobalAdmins, TenantAdmins, McpUsers, DelegatedAdmins tables.
    /// </summary>
    public interface IAdminRepository
    {
        // --- Global Admins ---
        Task<bool> IsGlobalAdminAsync(string upn);
        /// <summary>
        /// Resolves the platform role for a UPN: "GlobalAdmin", "GlobalReader", or null when there is no
        /// enabled GlobalAdmins row. Empty/missing Role on an existing enabled row ⇒ "GlobalAdmin" (back-compat).
        /// </summary>
        Task<string?> GetGlobalRoleAsync(string upn);
        Task<List<GlobalAdminEntry>> GetAllGlobalAdminsAsync();
        /// <summary>
        /// Inserts the UPN's platform role row with <paramref name="role"/> written out. Never upserts: a grant
        /// merged onto an existing row would rewrite its Role, and an empty Role reads as GlobalAdmin (D-461).
        /// False when the UPN already holds a row.
        /// </summary>
        Task<bool> AddGlobalAdminAsync(string upn, string addedBy, string role);
        /// <summary>
        /// Sets the Role on the UPN's platform role row, conditional on the ETag it was read with (D-458). Returns
        /// the role the row carried before (empty ⇒ GlobalAdmin), or null when the UPN holds no row. An unchanged
        /// role is not written, so the row keeps its ETag.
        /// </summary>
        Task<string?> SetGlobalRoleAsync(string upn, string role);
        /// <summary>
        /// Deletes the UPN's platform role row as read. Returns the role it carried (empty ⇒ GlobalAdmin), or null
        /// when the UPN holds no row.
        /// </summary>
        Task<string?> RemoveGlobalAdminAsync(string upn);

        // --- MCP Users ---
        Task<McpUserEntry?> GetMcpUserAsync(string upn);
        Task<List<McpUserEntry>> GetAllMcpUsersAsync();
        Task<bool> AddMcpUserAsync(string upn, string addedBy);
        Task<bool> RemoveMcpUserAsync(string upn);
        Task<bool> SetMcpUserEnabledAsync(string upn, bool isEnabled);
        Task<bool> SetMcpUserUsagePlanAsync(string upn, string? usagePlan);

        // --- Delegated Admins (scoped-global / "MSP mode") ---
        /// <summary>Every assignment row across all delegated admins (full-table scan — the management UI lists
        /// all grants; the table holds only admin assignments, so this stays small). Not a hot path.</summary>
        Task<List<DelegatedAdminEntry>> GetAllDelegatedAdminsAsync();
        /// <summary>All assignment rows for one delegated-admin UPN (PK scan), regardless of status/enabled.
        /// Callers that need only effective scope filter on Status==Active &amp;&amp; IsEnabled.</summary>
        Task<List<DelegatedAdminEntry>> GetDelegatedTenantsAsync(string upn);
        /// <summary>All assignment rows targeting one tenant (cross-partition RowKey scan — admin UI, not hot path).
        /// Powers the customer's "who manages my tenant?" view including pending requests.</summary>
        Task<List<DelegatedAdminEntry>> GetDelegatedAssigneesAsync(string tenantId);
        /// <summary>Creates or replaces an assignment row (upsert on PK=upn, RK=tenantId).</summary>
        Task<bool> UpsertDelegatedAdminAsync(string upn, string tenantId, string role, string status, string source, string grantedBy);
        Task<bool> SetDelegatedAdminEnabledAsync(string upn, string tenantId, bool isEnabled);
        Task<bool> RemoveDelegatedAdminAsync(string upn, string tenantId);

        // --- Tenant Groups (app-internal tenant bundles for delegated admins / "MSP mode") ---
        /// <summary>Creates a group (meta row) and returns the generated groupId.</summary>
        Task<string> CreateTenantGroupAsync(string name, string createdBy);
        /// <summary>
        /// Updates a group's meta row: <paramref name="name"/> and <paramref name="customerLabel"/> are each left
        /// unchanged when null; an empty label clears it. Returns false if the group does not exist.
        /// </summary>
        Task<bool> UpdateTenantGroupAsync(string groupId, string? name, string? customerLabel);
        /// <summary>Deletes a group: all rows in its partition (meta + membership) AND every UPN
        /// assignment referencing it (cross-partition RowKey scan of the assignments table).</summary>
        Task<bool> DeleteTenantGroupAsync(string groupId);
        /// <summary>All groups with their tenant members + assignee counts — for the management UI (not hot path).</summary>
        Task<List<TenantGroup>> GetAllTenantGroupsAsync();
        Task<TenantGroup?> GetTenantGroupAsync(string groupId);
        /// <summary>Creates the meta row of a tenant-OWNED (self-service) group if missing — idempotent, never touches an existing group.</summary>
        Task EnsureOwnedTenantGroupAsync(string groupId, string name, string ownerTenantId);
        /// <summary>Ids of every group partition holding a membership row for the tenant (cross-partition RowKey scan; existence is re-checked meta-backed by callers).</summary>
        Task<List<string>> GetGroupIdsContainingTenantAsync(string tenantId);
        Task<bool> AddTenantToGroupAsync(string groupId, string tenantId);
        Task<bool> RemoveTenantFromGroupAsync(string groupId, string tenantId);
        /// <summary>Tenant IDs (lowercase) in a group, excluding the meta row (HOT PATH — PartitionKey scan).</summary>
        Task<List<string>> GetGroupTenantsAsync(string groupId);
        /// <summary>The group's tenant members PLUS its meta-row flags from the same single partition read
        /// (HOT PATH — scope resolution). Null when the group does not exist (no meta row).</summary>
        Task<TenantGroupMembership?> GetGroupMembershipAsync(string groupId);
        /// <summary>Creates or replaces a UPN→group assignment.</summary>
        Task<bool> AssignGroupAsync(string upn, string groupId, string role, bool isEnabled, string assignedBy);
        Task<bool> UnassignGroupAsync(string upn, string groupId);
        /// <summary>All group assignments for one UPN (HOT PATH — PartitionKey point-scan; scope resolution).</summary>
        Task<List<TenantGroupAssignment>> GetGroupAssignmentsForUpnAsync(string upn);
        /// <summary>All UPNs assigned to one group (cross-partition RowKey scan — management UI, not hot path).</summary>
        Task<List<TenantGroupAssignment>> GetGroupAssigneesAsync(string groupId);

        // --- Admin identity bindings (tid + oid behind every cross-tenant-role UPN) ---
        /// <summary>The binding for a UPN, or null when none exists (⇒ no cross-tenant role resolves).</summary>
        Task<AdminIdentityBinding?> GetIdentityBindingAsync(string upn);
        /// <summary>Every binding — for the operator management UI (small table, not a hot path).</summary>
        Task<List<AdminIdentityBinding>> GetAllIdentityBindingsAsync();
        /// <summary>Every binding homed in one tenant (single-partition property filter) — the delegated slot count's attribution.</summary>
        Task<List<AdminIdentityBinding>> GetIdentityBindingsByHomeTenantAsync(string homeTenantId);
        /// <summary>Creates or replaces the binding for a UPN. <paramref name="objectId"/> null/empty ⇒ pinned on first sign-in.</summary>
        Task<bool> UpsertIdentityBindingAsync(string upn, string tenantId, string? objectId, string boundBy);
        /// <summary>
        /// Creates the binding only when the UPN has none (conditional insert): true when this call created it,
        /// false when one exists (left untouched). A grant never overwrites a binding another writer just made.
        /// </summary>
        Task<bool> TryAddIdentityBindingAsync(string upn, string tenantId, string? objectId, string boundBy);
        /// <summary>
        /// Pins <paramref name="objectId"/> onto an existing binding ONLY IF the binding is homed in
        /// <paramref name="tenantId"/> and has no object id yet (optimistic-concurrency guarded). Returns the
        /// binding as stored after the attempt (null when no binding exists) so the caller can re-verify.
        /// For an object id an operator supplied, and for an application's sign-in; a person's sign-in pins through
        /// <see cref="TryPinOnSignInAsync"/>.
        /// </summary>
        Task<AdminIdentityBinding?> TryPinIdentityObjectIdAsync(string upn, string tenantId, string objectId);
        /// <summary>
        /// A person's first-sign-in pin (D-462): <see cref="TryPinIdentityObjectIdAsync"/>, and only when the token
        /// (<paramref name="tokenIssuedAtUtc"/>, its <c>iat</c>) was issued after the binding's last write, judged on the row
        /// this call reads and conditional on it. Returns the binding as stored after the attempt: still unpinned when the
        /// token was older.
        /// </summary>
        Task<AdminIdentityBinding?> TryPinOnSignInAsync(string upn, string tenantId, string objectId, DateTime tokenIssuedAtUtc);
        /// <summary>
        /// Stamps the binding's last grant (a merge of that one column, whatever version is stored): a concurrent
        /// conditional delete read before it then fails. False when the UPN has no binding.
        /// </summary>
        Task<bool> TouchIdentityBindingAsync(string upn);
        /// <summary>
        /// The cross-tenant role tables (GlobalAdmins, McpUsers, DelegatedAdmins, TenantGroupAssignments) holding at least
        /// one row for the UPN, disabled rows included; empty when it holds none.
        /// </summary>
        Task<IReadOnlyList<string>> GetCrossTenantRowTablesAsync(string upn);
        /// <summary>
        /// Deletes the UPN's binding when the UPN holds no cross-tenant row any more, and with <paramref name="writtenBefore"/>
        /// only a binding last written before it; conditional on the binding as read. True when it was deleted. A binding
        /// lives exactly as long as its UPN holds a cross-tenant row.
        /// </summary>
        Task<bool> RemoveIdentityBindingIfUnusedAsync(string upn, DateTimeOffset? writtenBefore);
        /// <summary>
        /// Deletes cross-tenant role rows whose UPN has no binding and that were last written before
        /// <paramref name="writtenBefore"/> (leftovers of an offboarding, a hand edit or a restore). Returns each removed
        /// row as "table partition/row".
        /// </summary>
        Task<IReadOnlyList<string>> RemoveRowsWithoutBindingAsync(DateTimeOffset writtenBefore);

        // --- Tenant Members ---
        Task<List<TenantMember>> GetTenantMembersAsync(string tenantId);
        Task<bool> AddTenantMemberAsync(string tenantId, string upn, string addedBy, string role, bool canManageBootstrapTokens = false);
        /// <summary>
        /// Conditional insert of a member row: true when this call created it, false when a row for the
        /// UPN already exists (left untouched, whatever it says). The first-admin writers (activation
        /// seating the onboarding member, the first-user auto-admin) use this so a row the tenant already
        /// holds is never overwritten. Storage errors throw.
        /// </summary>
        Task<bool> TryAddTenantMemberAsync(string tenantId, string upn, string addedBy, string role);
        /// <summary>Deletes the member row: true when one was deleted, false when the tenant had none for the UPN.</summary>
        Task<bool> RemoveTenantMemberAsync(string tenantId, string upn);
        Task<bool> UpdateMemberPermissionsAsync(string tenantId, string upn, string role, bool canManageBootstrapTokens);
        /// <summary>Sets the member row's enabled flag: false when the tenant has no row for the UPN.</summary>
        Task<bool> SetTenantMemberEnabledAsync(string tenantId, string upn, bool isEnabled);
        Task<TenantMember?> GetTenantMemberAsync(string tenantId, string upn);
        /// <summary>
        /// Pins <paramref name="objectId"/> onto the member row ONLY IF it has no object id yet
        /// (optimistic-concurrency guarded, D-456). Returns the row as stored after the attempt (null when
        /// none exists) so the caller compares against whatever won a concurrent pin.
        /// </summary>
        Task<TenantMember?> TryPinTenantMemberObjectIdAsync(string tenantId, string upn, string objectId);
    }

    public class GlobalAdminEntry
    {
        public string Upn { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public DateTime AddedAt { get; set; }
        public string AddedBy { get; set; } = string.Empty;
        /// <summary>Platform role: "GlobalAdmin" (default) or "GlobalReader". Empty ⇒ GlobalAdmin (back-compat).</summary>
        public string Role { get; set; } = string.Empty;
    }

    /// <summary>
    /// One delegated-admin assignment: UPN X may access tenant Y at role Role. The "scoped global" tier
    /// (subset of tenants) between a single-tenant member and a platform GlobalAdmin. Surfaced as "MSP mode".
    /// </summary>
    public class DelegatedAdminEntry
    {
        public string Upn { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        /// <summary>Constants.DelegatedRoles: "DelegatedReader" (default) or "DelegatedAdmin".</summary>
        public string Role { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        /// <summary>Constants.DelegatedStatus: "Active" / "PendingApproval" / "Revoked". Only Active confers scope.</summary>
        public string Status { get; set; } = string.Empty;
        /// <summary>Constants.DelegatedSource: "OperatorGranted" / "CustomerDelegated".</summary>
        public string Source { get; set; } = string.Empty;
        public DateTime GrantedAt { get; set; }
        public string GrantedBy { get; set; } = string.Empty;
    }

    /// <summary>
    /// A Tenant Group: an app-internal named bundle of tenants. A delegated admin assigned to the
    /// group (see <see cref="TenantGroupAssignment"/>) gains read scope to every tenant in
    /// <see cref="TenantIds"/>. Adding a tenant to the group grants it to all assignees at once.
    /// </summary>
    public class TenantGroup
    {
        public string GroupId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        /// <summary>Tenant IDs (lowercase) in this group.</summary>
        public List<string> TenantIds { get; set; } = new();
        /// <summary>Number of UPNs assigned to this group (== <see cref="Assignees"/>.Count).</summary>
        public int AssigneeCount { get; set; }
        /// <summary>The UPNs assigned to this group (for the management UI).</summary>
        public List<TenantGroupAssignment> Assignees { get; set; } = new();
        /// <summary>The managing tenant that owns this self-service group (<c>msp-{tenantId}</c>); null for operator-created groups.</summary>
        public string? OwnerTenantId { get; set; }
        /// <summary>Operator-created groups only: the name a managed customer sees for this access instead of the neutral "Platform support"; absent when none is set. The group name itself never reaches a customer.</summary>
        public string? CustomerLabel { get; set; }
    }

    /// <summary>
    /// Hot-path projection of one Tenant Group: its tenant members and the meta-row flags that shape the
    /// scope they confer, read from the single group partition (see <see cref="IAdminRepository.GetGroupMembershipAsync"/>).
    /// </summary>
    public class TenantGroupMembership
    {
        public string GroupId { get; set; } = string.Empty;
        /// <summary>Tenant IDs (lowercase) in this group.</summary>
        public List<string> TenantIds { get; set; } = new();
    }

    /// <summary>
    /// The immutable Entra identity behind a cross-tenant-role UPN: the HOME tenant the UPN was granted for
    /// and, once known, the user's object id. A role row (GlobalAdmins / DelegatedAdmins / TenantGroupAssignments)
    /// confers nothing unless the caller's validated JWT matches this binding.
    /// </summary>
    public class AdminIdentityBinding
    {
        public string Upn { get; set; } = string.Empty;
        /// <summary>The admin's home Entra tenant id (lowercase GUID) — must equal the JWT tid.</summary>
        public string TenantId { get; set; } = string.Empty;
        /// <summary>The admin's Entra object id (lowercase GUID) — must equal the JWT oid. Empty ⇒ pinned on first sign-in.</summary>
        public string ObjectId { get; set; } = string.Empty;
        public string BoundBy { get; set; } = string.Empty;
        public DateTime BoundAt { get; set; }
        /// <summary>When the object id was pinned (grant time, or the first matching sign-in). Null while unpinned.</summary>
        public DateTime? ObjectIdPinnedAt { get; set; }
        /// <summary>
        /// When the binding was last written (storage timestamp): a grant, a rebind, a pin or a move. An unpinned binding is
        /// pinned only by a token issued after this.
        /// </summary>
        public DateTimeOffset? WrittenAt { get; set; }
        public bool IsObjectIdPinned => !string.IsNullOrEmpty(ObjectId);
    }

    /// <summary>One UPN→group assignment. PK=UPN, RK=groupId in storage.</summary>
    public class TenantGroupAssignment
    {
        public string Upn { get; set; } = string.Empty;
        public string GroupId { get; set; } = string.Empty;
        /// <summary>Constants.DelegatedRoles: "DelegatedReader" (default) or "DelegatedAdmin".</summary>
        public string Role { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public string AssignedBy { get; set; } = string.Empty;
        public DateTime AssignedAt { get; set; }
    }

    public class McpUserEntry
    {
        public string Upn { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public DateTime AddedAt { get; set; }
        public string AddedBy { get; set; } = string.Empty;
        public string? UsagePlan { get; set; }
    }

    public class TenantMember
    {
        public string Upn { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public string Role { get; set; } = "Admin";
        public bool IsEnabled { get; set; } = true;
        public bool CanManageBootstrapTokens { get; set; }
        public DateTime AddedAt { get; set; }
        public string AddedBy { get; set; } = string.Empty;
        /// <summary>The Entra object id of the account the row belongs to, pinned on its first sign-in in this tenant (D-456). Null while unpinned.</summary>
        public string? ObjectId { get; set; }
    }

}
