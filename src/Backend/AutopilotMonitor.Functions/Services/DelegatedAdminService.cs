using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Resolves and manages <b>delegated admin</b> assignments — the "scoped global" tier between a
/// single-tenant member and a platform GlobalAdmin. A delegated admin may read (and later write) a
/// SUBSET of tenants: exactly the tenants for which it holds an Active, enabled DelegatedAdmins row.
/// Externally this is surfaced as "MSP mode".
///
/// Assignment rows are keyed on UPN, but RESOLUTION is keyed on the caller's full <see cref="AdminIdentity"/>
/// (identical to <see cref="GlobalAdminService"/>): the resolved rows confer scope only when the caller's
/// validated JWT tid + oid match the UPN's identity binding (<see cref="AdminIdentityBindingService"/>) — a
/// foreign-tenant token carrying a matching UPN string resolves an empty scope. The effective scope is then
/// GATED on the caller's home tenant (JWT tid) being Pro — the MSP seat is a Pro capability of the tenant
/// the admin is homed in, while the managed targets may be any edition. Row resolution is cached briefly
/// (UPN-keyed; binding + gate applied per call); every mutation invalidates the cache.
///
/// An assignment to a tenant's self-service group (<see cref="Constants.TenantGroupIds"/>) confers scope only
/// while its assignee is an ENABLED member of the owning tenant and bound to it as home — re-checked at every row
/// resolution, so a person removed or disabled under Access Management stops reading the managed customers on
/// every path, and a self-service grant resolves only under the owner's sign-in (which is why the owner's member
/// actions cut its live streams under the owner alone, see <see cref="LiveStreamRevoker"/>).
/// </summary>
public class DelegatedAdminService
{
    private readonly IAdminRepository _adminRepo;
    private readonly AdminIdentityBindingService _bindings;
    private readonly TenantEntitlementService _entitlementService;
    private readonly IMemoryCache _cache;
    private readonly ILogger<DelegatedAdminService> _logger;
    // Per-process cache: on scaled-out Flex Consumption, the scope invalidation in UpsertAsync/revoke
    // only clears the mutating instance, so other instances serve a stale delegated (MSP) scope until
    // expiry. A short TTL caps that cross-instance window so a granted/revoked delegated assignment
    // self-heals in seconds. The lookup is a small Table Storage query. Do NOT raise this back to
    // minutes "for performance" — it reintroduces the role flip-flop (see TenantAdminsService).
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

    public DelegatedAdminService(
        IAdminRepository adminRepo,
        AdminIdentityBindingService bindings,
        TenantEntitlementService entitlementService,
        IMemoryCache cache,
        ILogger<DelegatedAdminService> logger)
    {
        _adminRepo = adminRepo;
        _bindings = bindings;
        _entitlementService = entitlementService;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>The container's pick: the member pin decides whether a self-service grant reaches the caller (D-456).</summary>
    public DelegatedAdminService(
        IAdminRepository adminRepo,
        AdminIdentityBindingService bindings,
        TenantEntitlementService entitlementService,
        IMemoryCache cache,
        ILogger<DelegatedAdminService> logger,
        MemberObjectIdPin pin)
        : this(adminRepo, bindings, entitlementService, cache, logger)
    {
        _pin = pin;
    }

    private readonly MemberObjectIdPin? _pin;

    /// <summary>
    /// Resolves the caller's effective delegated scope: the set of tenants it may access and the role per
    /// tenant. Only <see cref="Constants.DelegatedStatus.Active"/> + enabled rows with a recognized role
    /// contribute; pending/revoked/disabled/unknown-role rows are ignored (fail-closed). Cached briefly (see _cacheDuration).
    /// Returns an empty (never null) scope for a caller with no effective assignments — including a caller
    /// whose identity is incomplete (null) or whose tid/oid do not match the UPN's identity binding.
    /// <para>
    /// <b>Entitlement gate (single choke-point for ALL delegated-scope consumers):</b> delegated ("MSP")
    /// access is a Pro capability of the caller's HOME tenant — the tenant that pays for the MSP
    /// seat (<see cref="AdminIdentity.TenantId"/> = the validated JWT tid, unforgeable). The MANAGED
    /// (target) tenants may be any edition — an MSP on Pro may manage Community customers.
    /// A non-Pro home tenant ⇒ empty scope (fail-closed). Grant rows stay
    /// untouched; they become inert and resurrect when the home tenant upgrades / trials.
    /// Binding check and gate sit AFTER the cache read so the cached scope stays pure (keyed on UPN only)
    /// and a rebind / home-tenant edition change converges within the respective cache TTLs.
    /// </para>
    /// </summary>
    public virtual Task<DelegatedScope> GetScopeAsync(AdminIdentity? identity)
        => ResolveScopeAsync(identity, bypassRowCache: false);

    /// <summary>
    /// <see cref="GetScopeAsync"/> with the assignment rows and the self-service membership read fresh, never
    /// from this instance's cache (the fresh result is written back). For decisions that outlive the request —
    /// a SignalR group join keeps streaming until the connection drops, and the client re-joins right after a
    /// revoke, possibly on an instance whose cached scope predates it. Binding and entitlement keep their caches.
    /// </summary>
    public virtual Task<DelegatedScope> GetFreshScopeAsync(AdminIdentity? identity)
        => ResolveScopeAsync(identity, bypassRowCache: true);

    private async Task<DelegatedScope> ResolveScopeAsync(AdminIdentity? identity, bool bypassRowCache)
    {
        if (identity == null)
            return DelegatedScope.Empty;

        // Composed per caller BEFORE the binding check: a self-service grant counts only while its owner
        // member row belongs to the caller (D-456). Against the binding instead, a fresh self-service
        // binding (created unpinned, pinned only inside IsBoundAsync) would never get its first pin.
        var scope = Compose(await GetRowScopeAsync(identity.Upn, bypassRowCache), identity);
        if (scope.IsEmpty)
            return scope;

        // Identity binding BEFORE the entitlement gate: an unbound/mismatched caller must not even trigger
        // a home-tenant edition lookup, and the mismatch Warning is the more important signal.
        if (!await _bindings.IsBoundAsync(identity))
            return DelegatedScope.Empty;

        var gated = await ApplyHomeTenantGateAsync(scope, identity.Upn, identity.TenantId);

        // An application principal reads managed tenants, it never administers them: whatever role its rows
        // carry (a GA grant on global/delegated-admins could say DelegatedAdmin), the scope it presents is
        // capped to DelegatedReader. Enforced at resolution so no grant path has to remember the rule.
        return identity.IsCapped ? gated.AsReaderOnly() : gated;
    }

    /// <summary>
    /// The operator grants plus each self-service grant whose owner member row admits the caller (D-456: an
    /// unpinned row, the caller's own pin, or shadow mode). A tenant reached both ways keeps the stronger role.
    /// </summary>
    private DelegatedScope Compose(RowScope rows, AdminIdentity identity)
    {
        if (rows.SelfService.Count == 0)
            return rows.Base;

        Dictionary<string, string>? roles = null;
        foreach (var grant in rows.SelfService)
        {
            if (_pin != null && !_pin.Admits(grant.OwnerTenantId, identity.Upn, grant.MemberObjectId, identity.ObjectId))
                continue;
            roles ??= rows.Base.TenantIds.ToDictionary(t => t, t => rows.Base.RoleFor(t)!, StringComparer.OrdinalIgnoreCase);
            foreach (var tenantId in grant.TenantIds)
            {
                if (roles.TryGetValue(tenantId, out var existing) && IsStronger(existing, grant.Role))
                    continue;
                roles[tenantId] = grant.Role;
            }
        }
        return roles == null ? rows.Base : new DelegatedScope(roles);
    }

    /// <summary>The scope the assignment ROWS (direct + group-derived) confer on a UPN, ignoring identity binding
    /// and entitlement. Cached briefly (UPN-keyed); <paramref name="bypassCache"/> skips the read, never the write.</summary>
    private async Task<RowScope> GetRowScopeAsync(string upn, bool bypassCache)
    {
        var cacheKey = PrincipalCacheKeys.DelegatedScope(upn);
        if (!bypassCache && _cache.TryGetValue<RowScope>(cacheKey, out var cached) && cached != null)
            return cached;

        var rows = await _adminRepo.GetDelegatedTenantsAsync(upn);
        var tenantRoles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!row.IsEnabled || row.Status != Constants.DelegatedStatus.Active)
                continue;

            var role = NormalizeRole(row.Role, upn, row.TenantId);
            if (role == null)
                continue;

            // A duplicate (admin, tenant) RowKey is impossible in Table Storage, but if two rows ever
            // collide on tenantId casing, the stronger role wins (DelegatedAdmin > DelegatedReader).
            if (tenantRoles.TryGetValue(row.TenantId, out var existing) && IsStronger(existing, role))
                continue;
            tenantRoles[row.TenantId] = role;
        }

        // Group-derived tenants: a UPN assigned to a Tenant Group inherits read scope to every
        // tenant in that group. This is the MSP convenience — assign the UPN once, manage the tenant
        // set on the group. Same fail-closed + stronger-role-wins merge as direct grants; a tenant
        // present both directly and via a group keeps the stronger role. Membership changes converge
        // within the cache TTL (no separate per-group cache by design).
        var selfService = new List<SelfServiceGrant>();
        var groupAssignments = await _adminRepo.GetGroupAssignmentsForUpnAsync(upn);
        foreach (var assignment in groupAssignments)
        {
            if (!assignment.IsEnabled)
                continue;

            var role = NormalizeRole(assignment.Role, upn, $"group:{assignment.GroupId}");
            if (role == null)
                continue;

            // A self-service group's assignees are its owner's own members, so the precondition of that grant is
            // re-checked here, not trusted from grant time: no enabled TenantAdmins row in the owning tenant (removed,
            // disabled, or the read failed) ⇒ the assignment confers nothing.
            var owner = Constants.TenantGroupIds.OwnerOf(assignment.GroupId);
            var ownerMember = owner != null ? await _adminRepo.GetTenantMemberAsync(owner, upn) : null;
            if (owner != null && ownerMember?.IsEnabled != true)
            {
                _logger.LogWarning(
                    "[DelegatedAdmin] Ignoring the assignment of {Upn} to self-service group {GroupId}: not an enabled member of the owning tenant {OwnerTenantId}",
                    upn, assignment.GroupId, owner);
                continue;
            }

            // The assignment bound the person to the owner as home; only a Global Admin's rebind moves them. Without
            // this check a rebound assignee would read the owner's customers under another tenant's sign-in.
            if (owner != null && !string.Equals((await _bindings.GetAsync(upn))?.TenantId, owner, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "[DelegatedAdmin] Ignoring the assignment of {Upn} to self-service group {GroupId}: not bound to the owning tenant {OwnerTenantId}",
                    upn, assignment.GroupId, owner);
                continue;
            }

            // Members from ONE partition read (meta-backed: a missing meta row ⇒ no group, no scope).
            var membership = await _adminRepo.GetGroupMembershipAsync(assignment.GroupId);
            if (membership == null)
                continue;
            var tenantIds = membership.TenantIds.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

            // Self-service: kept apart with its owner member's pin, decided per caller in Compose (D-456).
            if (owner != null)
            {
                selfService.Add(new SelfServiceGrant(owner, ownerMember!.ObjectId, tenantIds, role));
                continue;
            }

            foreach (var tenantId in tenantIds)
            {
                if (tenantRoles.TryGetValue(tenantId, out var existing) && IsStronger(existing, role))
                    continue;
                tenantRoles[tenantId] = role;
            }
        }

        // Entitlement gate (single choke-point for ALL delegated-scope consumers — policy rescue,
        // AllowedTenantIds, delegated config/all, MCP auto-grant): delegated ("MSP") access is a
        // Pro capability of the caller's HOME tenant (the tenant paying for the MSP seat) —
        // NOT of the managed targets. A Pro MSP may manage Community customers. Resolution
        // failure / unknown home tenant counts as Community (fail-closed inside the entitlement
        // service), which empties the scope. Grant rows stay untouched — inert until upgrade/trial.
        var rowScope = new RowScope(
            tenantRoles.Count == 0 ? DelegatedScope.Empty : new DelegatedScope(tenantRoles), selfService);
        _cache.Set(cacheKey, rowScope, _cacheDuration);
        return rowScope;
    }

    /// <summary>
    /// What the assignment rows confer on a UPN: the operator grants (direct and operator groups) and, kept
    /// apart, each self-service grant with the object id its owner member row is pinned to.
    /// </summary>
    private sealed record RowScope(DelegatedScope Base, IReadOnlyList<SelfServiceGrant> SelfService);

    /// <summary>One self-service group assignment: owner tenant, the owner member row's pin (null while unpinned), the group's tenants and role.</summary>
    private sealed record SelfServiceGrant(string OwnerTenantId, string? MemberObjectId, IReadOnlyList<string> TenantIds, string Role);

    /// <summary>
    /// Empties a non-empty scope when the caller's home tenant is not Pro. Applied after
    /// every cache read/write so the cached scope stays pure (UPN-keyed) — the edition lookup has
    /// its own 5-minute config cache, so this adds no per-request storage I/O in the steady state.
    /// </summary>
    private async Task<DelegatedScope> ApplyHomeTenantGateAsync(DelegatedScope scope, string upn, string callerHomeTenantId)
    {
        // The ENTITLEMENT, not the edition: a tenant whose Pro is conferred by its own managing tenant
        // is Pro without the delegation right (no transitive delegation).
        if ((await _entitlementService.GetEntitlementsAsync(callerHomeTenantId)).DelegatedAdminAllowed)
            return scope;

        _logger.LogInformation(
            "[DelegatedAdmin] Suppressing delegated scope for {Upn} — home tenant {HomeTenantId} is not Pro (MSP seat requires the Pro plan)",
            upn, callerHomeTenantId);
        return DelegatedScope.Empty;
    }

    /// <summary>
    /// Creates or replaces an assignment, then invalidates the UPN's cached scope. Binds the UPN to its home
    /// tenant (and object id, when known) FIRST — an assignment without a binding is inert, and a binding
    /// conflict (UPN already homed elsewhere) aborts before any row is written.
    /// </summary>
    /// <exception cref="IdentityBindingConflictException">The UPN is already bound to a different identity.</exception>
    public async Task<DelegatedAdminEntry> UpsertAsync(
        string upn, string tenantId, string role, string status, string source, string grantedBy,
        string homeTenantId, string? objectId, SignInHint? signIn = null)
    {
        upn = upn.ToLowerInvariant();
        tenantId = tenantId.ToLowerInvariant();
        grantedBy = grantedBy.ToLowerInvariant();

        await _bindings.EnsureBoundAsync(upn, homeTenantId, objectId, grantedBy, signIn);
        await _adminRepo.UpsertDelegatedAdminAsync(upn, tenantId, role, status, source, grantedBy);
        await _bindings.EnsureStillBoundAsync(upn, homeTenantId, objectId, grantedBy);
        Invalidate(upn);

        return new DelegatedAdminEntry
        {
            Upn = upn,
            TenantId = tenantId,
            Role = role,
            IsEnabled = true,
            Status = status,
            Source = source,
            GrantedAt = DateTime.UtcNow,
            GrantedBy = grantedBy
        };
    }

    public async Task<bool> SetEnabledAsync(string upn, string tenantId, bool isEnabled)
    {
        upn = upn.ToLowerInvariant();
        tenantId = tenantId.ToLowerInvariant();
        var ok = await _adminRepo.SetDelegatedAdminEnabledAsync(upn, tenantId, isEnabled);
        Invalidate(upn);
        return ok;
    }

    public async Task<bool> RemoveAsync(string upn, string tenantId)
    {
        upn = upn.ToLowerInvariant();
        tenantId = tenantId.ToLowerInvariant();
        var ok = await _adminRepo.RemoveDelegatedAdminAsync(upn, tenantId);
        Invalidate(upn);
        if (ok)
            await _bindings.ReleaseIfUnusedAsync(upn);
        return ok;
    }

    /// <summary>Every assignment row across all delegated admins — for the operator/GA management UI.</summary>
    public Task<List<DelegatedAdminEntry>> GetAllAsync()
        => _adminRepo.GetAllDelegatedAdminsAsync();

    // --- Tenant Groups (app-internal tenant bundles) ---
    //
    // ALL group mutations go through the service (never the repo directly) so the delegated-scope
    // cache is invalidated in lockstep — otherwise a removed tenant / unassigned UPN keeps stale auth
    // scope until TTL expiry. As with direct grants, Invalidate clears only THIS instance's cache; other
    // scaled-out instances self-heal within the short TTL (see _cacheDuration). Mutations that change the
    // tenant SET of a group (add/remove tenant, delete) invalidate EVERY current assignee.
    //
    // groupId is normalized to lowercase at this boundary so the opaque key is case-insensitive for any
    // (e.g. hand-crafted external) caller. Generated IDs are already lowercase hex GUIDs, so this is lossless.

    /// <summary>Read-through: all groups with tenant members + assignee counts (management UI).</summary>
    public Task<List<TenantGroup>> GetAllGroupsAsync() => _adminRepo.GetAllTenantGroupsAsync();

    /// <summary>Read-through: one group with its tenant members + assignee count.</summary>
    public Task<TenantGroup?> GetGroupAsync(string groupId) => _adminRepo.GetTenantGroupAsync(NormalizeGroupId(groupId));

    /// <summary>Read-through: all UPNs assigned to a group (management UI).</summary>
    public Task<List<TenantGroupAssignment>> GetGroupAssigneesAsync(string groupId)
        => _adminRepo.GetGroupAssigneesAsync(NormalizeGroupId(groupId));

    /// <summary>Creates a group (no scope effect — a fresh group has no assignees).</summary>
    public Task<string> CreateGroupAsync(string name, string createdBy)
        => _adminRepo.CreateTenantGroupAsync(name, createdBy);

    /// <summary>Renames a group and/or sets its customer label (null = unchanged) — no scope effect, no invalidation needed.</summary>
    public Task<bool> UpdateGroupAsync(string groupId, string? name, string? customerLabel)
        => _adminRepo.UpdateTenantGroupAsync(NormalizeGroupId(groupId), name, customerLabel);

    /// <summary>Creates a tenant-OWNED (self-service) group's meta row if missing — no scope effect (a fresh group has no members).</summary>
    public Task EnsureOwnedGroupAsync(string groupId, string name, string ownerTenantId)
        => _adminRepo.EnsureOwnedTenantGroupAsync(NormalizeGroupId(groupId), name, ownerTenantId);

    /// <summary>Deletes a group and all its assignments; invalidates every (former) assignee's scope.</summary>
    public async Task<bool> DeleteGroupAsync(string groupId)
    {
        groupId = NormalizeGroupId(groupId);
        // Capture assignees BEFORE the cascade delete removes their assignment rows.
        var assignees = await _adminRepo.GetGroupAssigneesAsync(groupId);
        var ok = await _adminRepo.DeleteTenantGroupAsync(groupId);
        InvalidateAll(assignees);
        foreach (var assignee in assignees)
            await _bindings.ReleaseIfUnusedAsync(assignee.Upn);
        return ok;
    }

    /// <summary>
    /// Adds a tenant to a group; every assignee gains it — invalidate them so it takes effect now.
    /// Returns false (no-op) if the group does not exist (meta-backed) — prevents a "ghost" group
    /// being conjured from a lone membership row.
    /// </summary>
    public async Task<bool> AddTenantToGroupAsync(string groupId, string tenantId)
    {
        groupId = NormalizeGroupId(groupId);
        if (await _adminRepo.GetTenantGroupAsync(groupId) == null)
            return false;

        var ok = await _adminRepo.AddTenantToGroupAsync(groupId, tenantId);
        await InvalidateGroupAssigneesAsync(groupId);
        return ok;
    }

    /// <summary>
    /// Removes a tenant from a group (REVOKE flow); invalidate every assignee immediately. Returns false
    /// (no-op, no invalidation) if the group does not exist or the tenant is not currently a member — so a
    /// typo cannot return success and write false "access removed" audit rows.
    /// </summary>
    public async Task<bool> RemoveTenantFromGroupAsync(string groupId, string tenantId)
    {
        groupId = NormalizeGroupId(groupId);
        tenantId = tenantId.ToLowerInvariant();
        var group = await _adminRepo.GetTenantGroupAsync(groupId);
        if (group == null || !group.TenantIds.Contains(tenantId))
            return false;

        var ok = await _adminRepo.RemoveTenantFromGroupAsync(groupId, tenantId);
        await InvalidateGroupAssigneesAsync(groupId);
        return ok;
    }

    /// <summary>
    /// Assigns a UPN to a group; invalidates that UPN's scope. Returns false (no-op) if the group does
    /// not exist (meta-backed) — so the service fully owns the existence invariant, independent of any caller
    /// pre-check, and a delete racing an assign can't leave a dangling assignment row.
    /// </summary>
    /// <exception cref="IdentityBindingConflictException">The UPN is already bound to a different identity.</exception>
    public async Task<bool> AssignGroupAsync(
        string upn, string groupId, string role, bool isEnabled, string assignedBy, string homeTenantId, string? objectId,
        SignInHint? signIn = null)
    {
        groupId = NormalizeGroupId(groupId);
        if (await _adminRepo.GetTenantGroupAsync(groupId) == null)
            return false;

        upn = upn.ToLowerInvariant();
        // Binding first (see UpsertAsync): an assignment without a binding is inert; a conflict aborts.
        await _bindings.EnsureBoundAsync(upn, homeTenantId, objectId, assignedBy, signIn);
        var ok = await _adminRepo.AssignGroupAsync(upn, groupId, role, isEnabled, assignedBy);
        await _bindings.EnsureStillBoundAsync(upn, homeTenantId, objectId, assignedBy);
        Invalidate(upn);
        return ok;
    }

    /// <summary>
    /// Unassigns a UPN from a group (REVOKE flow); invalidates that UPN's scope immediately. Returns false
    /// (no-op, no invalidation) if the UPN is not currently assigned to the group — so a mistyped UPN can't
    /// return success and write false "access removed" audit rows.
    /// </summary>
    public async Task<bool> UnassignGroupAsync(string upn, string groupId)
    {
        upn = upn.ToLowerInvariant();
        groupId = NormalizeGroupId(groupId);

        var assignments = await _adminRepo.GetGroupAssignmentsForUpnAsync(upn);
        var isAssigned = false;
        foreach (var assignment in assignments)
        {
            if (string.Equals(assignment.GroupId, groupId, StringComparison.Ordinal))
            {
                isAssigned = true;
                break;
            }
        }
        if (!isAssigned)
            return false;

        var ok = await _adminRepo.UnassignGroupAsync(upn, groupId);
        Invalidate(upn);
        await _bindings.ReleaseIfUnusedAsync(upn);
        return ok;
    }

    /// <summary>Invalidates the cached scope of every current assignee of a group.</summary>
    private async Task InvalidateGroupAssigneesAsync(string groupId)
        => InvalidateAll(await _adminRepo.GetGroupAssigneesAsync(groupId));

    private void InvalidateAll(IEnumerable<TenantGroupAssignment> assignees)
    {
        foreach (var assignee in assignees)
            Invalidate(assignee.Upn);
    }

    private void Invalidate(string upn) => _cache.Remove(PrincipalCacheKeys.DelegatedScope(upn));

    /// <summary>Normalizes the opaque groupId to lowercase so the storage key is case-insensitive to callers.</summary>
    private static string NormalizeGroupId(string groupId) => (groupId ?? string.Empty).ToLowerInvariant();

    /// <summary>Empty/missing role defaults to the least-privileged DelegatedReader; an unrecognized
    /// role is dropped (fail-closed) rather than silently granting access.</summary>
    private string? NormalizeRole(string role, string upn, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(role))
            return Constants.DelegatedRoles.DelegatedReader;
        if (role == Constants.DelegatedRoles.DelegatedReader || role == Constants.DelegatedRoles.DelegatedAdmin)
            return role;

        _logger.LogWarning("Unrecognized delegated Role '{Role}' for {Upn} on tenant {TenantId} — ignoring row",
            role, upn, tenantId);
        return null;
    }

    private static bool IsStronger(string existing, string candidate)
        => existing == Constants.DelegatedRoles.DelegatedAdmin
           && candidate == Constants.DelegatedRoles.DelegatedReader;
}

/// <summary>
/// Immutable resolved delegated scope: which tenants a UPN may access and at what role. Empty when the
/// caller is not a delegated admin. Consumed by the auth middleware to gate cross-tenant access against
/// a subset (vs. the all-or-nothing GlobalAdmin scope).
/// </summary>
public sealed class DelegatedScope
{
    public static readonly DelegatedScope Empty = new(new Dictionary<string, string>());

    private readonly IReadOnlyDictionary<string, string> _tenantRoles;

    public DelegatedScope(IReadOnlyDictionary<string, string> tenantRoles)
    {
        _tenantRoles = tenantRoles;
    }

    /// <summary>Tenant IDs (lowercase) this scope grants access to.</summary>
    public IReadOnlyCollection<string> TenantIds => (IReadOnlyCollection<string>)_tenantRoles.Keys;

    /// <summary>The same tenants, every role lowered to DelegatedReader (the application-principal cap).</summary>
    public DelegatedScope AsReaderOnly()
    {
        if (_tenantRoles.Values.All(r => r == Constants.DelegatedRoles.DelegatedReader))
            return this;
        var readerRoles = _tenantRoles.Keys.ToDictionary(t => t, _ => Constants.DelegatedRoles.DelegatedReader, StringComparer.OrdinalIgnoreCase);
        return new DelegatedScope(readerRoles);
    }

    public bool IsEmpty => _tenantRoles.Count == 0;

    /// <summary>True if the scope grants access to the given tenant (any delegated role).</summary>
    public bool Covers(string? tenantId)
        => !string.IsNullOrEmpty(tenantId) && _tenantRoles.ContainsKey(tenantId);

    /// <summary>The delegated role for a tenant, or null if not covered.</summary>
    public string? RoleFor(string? tenantId)
        => tenantId != null && _tenantRoles.TryGetValue(tenantId, out var r) ? r : null;

    /// <summary>True if the scope grants write (DelegatedAdmin) on the given tenant.</summary>
    public bool CanWrite(string? tenantId)
        => RoleFor(tenantId) == Constants.DelegatedRoles.DelegatedAdmin;
}

/// <summary>
/// Entity representing a delegated admin assignment in Table Storage.
/// PartitionKey = delegated-admin UPN (lowercase); RowKey = TenantId (lowercase).
/// </summary>
public class DelegatedAdminEntity : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty; // UPN (lowercase)
    public string RowKey { get; set; } = string.Empty;       // TenantId (lowercase)
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    /// <summary>The delegated admin's UPN (lowercase) — denormalized copy of PartitionKey.</summary>
    public string Upn { get; set; } = string.Empty;

    /// <summary>The managed tenant ID (lowercase) — denormalized copy of RowKey.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary><see cref="Constants.DelegatedRoles"/>: DelegatedReader (default) or DelegatedAdmin.</summary>
    public string Role { get; set; } = Constants.DelegatedRoles.DelegatedReader;

    /// <summary>Whether this assignment is currently enabled (soft toggle, independent of Status).</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary><see cref="Constants.DelegatedStatus"/>: Active / PendingApproval / Revoked.</summary>
    public string Status { get; set; } = Constants.DelegatedStatus.Active;

    /// <summary><see cref="Constants.DelegatedSource"/>: OperatorGranted / CustomerDelegated.</summary>
    public string Source { get; set; } = Constants.DelegatedSource.OperatorGranted;

    /// <summary>When this assignment was created.</summary>
    public DateTime GrantedDate { get; set; }

    /// <summary>UPN of the principal who created this assignment (operator GA, or customer tenant admin).</summary>
    public string GrantedBy { get; set; } = string.Empty;
}

/// <summary>
/// A row in the <see cref="Constants.TableNames.TenantGroups"/> table. Two row layouts share the
/// class, discriminated by <see cref="RowKey"/>:
/// <list type="bullet">
/// <item>PK = groupId, RK = <see cref="MetaRowKey"/> — group metadata (<see cref="Name"/>, creator).</item>
/// <item>PK = groupId, RK = tenantId (lowercase) — one membership row per tenant in the group.</item>
/// </list>
/// A group is an app-internal named bundle of tenants; a delegated admin assigned to it (see
/// <see cref="TenantGroupAssignmentEntity"/>) gains read scope to every tenant member.
/// </summary>
public class TenantGroupEntity : ITableEntity
{
    /// <summary>The reserved RowKey of the per-group metadata row. Tenant IDs are GUIDs and never collide with it.</summary>
    public const string MetaRowKey = "meta";

    public string PartitionKey { get; set; } = string.Empty; // groupId
    public string RowKey { get; set; } = string.Empty;       // "meta" or tenantId (lowercase)
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    /// <summary>Display name (meta row only; empty on membership rows).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>UPN of the GlobalAdmin who created the group (meta row only).</summary>
    public string CreatedBy { get; set; } = string.Empty;

    /// <summary>
    /// When the group was created (meta row only). NULLABLE on purpose: membership rows leave it unset, and
    /// Azure Table Storage rejects a default(DateTime) (0001-01-01) — below the Edm.DateTime minimum of 1601 —
    /// which would make every membership-row write throw. A null DateTime? is simply omitted (valid).
    /// </summary>
    public DateTime? CreatedDate { get; set; }

    /// <summary>The managed tenant ID (lowercase) — denormalized copy of RowKey on membership rows; empty on meta.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Meta row only: the managing tenant that owns this self-service group (see <see cref="Constants.TenantGroupIds"/>); null on operator-created groups.</summary>
    public string? OwnerTenantId { get; set; }

    /// <summary>Meta row only: the name a managed customer sees for an operator-created group (see <see cref="DelegationSelfService.CustomerNameOf"/>); null or empty when none is set.</summary>
    public string? CustomerLabel { get; set; }
}

/// <summary>
/// A row in the <see cref="Constants.TableNames.TenantGroupAssignments"/> table: delegated-admin UPN X
/// is assigned to group T at role <see cref="Role"/>. PK = UPN (lowercase), RK = groupId. Resolving
/// a UPN's scope point-scans this by PK, then expands each group into its tenant members. Written by operators
/// and by self-service delegation (no PendingApproval flow); fail-closed — only enabled + recognized-role
/// assignments confer scope, and a self-service assignment only while its assignee is an enabled member of the owner.
/// </summary>
public class TenantGroupAssignmentEntity : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty; // UPN (lowercase)
    public string RowKey { get; set; } = string.Empty;       // groupId
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    /// <summary>The delegated admin's UPN (lowercase) — denormalized copy of PartitionKey.</summary>
    public string Upn { get; set; } = string.Empty;

    /// <summary>The group ID — denormalized copy of RowKey.</summary>
    public string GroupId { get; set; } = string.Empty;

    /// <summary><see cref="Constants.DelegatedRoles"/>: DelegatedReader (default) or DelegatedAdmin.</summary>
    public string Role { get; set; } = Constants.DelegatedRoles.DelegatedReader;

    /// <summary>Whether this assignment is currently enabled (soft toggle).</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>UPN of the GlobalAdmin who created this assignment.</summary>
    public string AssignedBy { get; set; } = string.Empty;

    /// <summary>When this assignment was created.</summary>
    public DateTime AssignedDate { get; set; }
}
