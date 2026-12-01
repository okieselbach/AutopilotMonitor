using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Service for managing Tenant Admin permissions
/// Tenant Admins have full access to their specific tenant's configuration, sessions, and diagnostics
/// </summary>
public class TenantAdminsService
{
    private readonly IAdminRepository _adminRepo;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TenantAdminsService> _logger;
    // Authorization state is cached per-process (IMemoryCache). On a scaled-out Flex Consumption
    // plan InvalidateMemberCache only clears the instance that handled the grant/revoke mutation;
    // other warm instances keep serving the stale role until their entry expires. A short TTL caps
    // that cross-instance divergence window so a revoked or changed role self-heals in seconds
    // instead of minutes. Only an ENABLED membership is cached: a missing or disabled row is re-read
    // on every call, because the grant that ends it may run where no invalidation reaches this
    // process (activation promotes the onboarding member on the queue worker) and a cached "no"
    // answered that new admin as a roleless user. The underlying lookup is a single Table Storage
    // point-read (PK+RK), so the extra reads are negligible. Do NOT raise this back to minutes
    // "for performance" — it reintroduces the role flip-flop. Matches the 30s cross-instance
    // revalidation convention used by BlockedDeviceService.
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

    public TenantAdminsService(
        IAdminRepository adminRepo,
        IMemoryCache cache,
        ILogger<TenantAdminsService> logger)
    {
        _adminRepo = adminRepo;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// The shorter constructors stay for the tests that mock the service with positional arguments
    /// (Moq does not fill optional parameters); the container picks the longest satisfiable one.
    /// </summary>
    public TenantAdminsService(
        IAdminRepository adminRepo,
        IMemoryCache cache,
        ILogger<TenantAdminsService> logger,
        Push.IPushDeviceRevoker pushRevoker)
        : this(adminRepo, cache, logger)
    {
        _pushRevoker = pushRevoker;
    }

    /// <summary>With the audit repository, which records every first-admin seat in the tenant's audit log.</summary>
    public TenantAdminsService(
        IAdminRepository adminRepo,
        IMemoryCache cache,
        ILogger<TenantAdminsService> logger,
        Push.IPushDeviceRevoker pushRevoker,
        IMaintenanceRepository auditRepo)
        : this(adminRepo, cache, logger, pushRevoker)
    {
        _auditRepo = auditRepo;
    }

    /// <summary>The container's pick: the member pin decides whose a pinned row is (D-456).</summary>
    public TenantAdminsService(
        IAdminRepository adminRepo,
        IMemoryCache cache,
        ILogger<TenantAdminsService> logger,
        Push.IPushDeviceRevoker pushRevoker,
        IMaintenanceRepository auditRepo,
        MemberObjectIdPin pin)
        : this(adminRepo, cache, logger, pushRevoker, auditRepo)
    {
        _pin = pin;
    }

    private readonly Push.IPushDeviceRevoker? _pushRevoker;
    private readonly IMaintenanceRepository? _auditRepo;
    private readonly MemberObjectIdPin? _pin;

    /// <summary>
    /// Role-loss hook (K6): a member who is removed, disabled or demoted below Operator loses the
    /// paired push devices of this tenant — wipe push first, then the rows. Fail-soft.
    /// </summary>
    private Task RevokePushDevicesAsync(string tenantId, string upn, string reason)
        => _pushRevoker?.RevokeOwnerAsync(Notifications.NotificationScope.Tenant(tenantId), upn, reason) ?? Task.CompletedTask;

    /// <summary>
    /// Seats a user as Tenant Admin unless the tenant already holds a row for them: true when the row was
    /// created, false when one exists (left untouched, whatever it says). The two first-admin writers,
    /// activation seating the onboarding member and auth/me's first-user auto-admin, go through here, so
    /// neither can overwrite a row the tenant set (disabled, demoted) nor race the other for the same UPN.
    /// </summary>
    public virtual async Task<bool> TryAddTenantAdminAsync(string tenantId, string upn, string addedBy)
    {
        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();
        addedBy = addedBy.ToLowerInvariant();

        if (!await _adminRepo.TryAddTenantMemberAsync(tenantId, upn, addedBy, Constants.TenantRoles.Admin))
            return false;

        InvalidateMemberCache(tenantId, upn);

        _logger.LogInformation("Added Tenant Admin: {Upn} to tenant {TenantId} by {AddedBy}", upn, tenantId, addedBy);
        await RecordSeatAsync(tenantId, upn, addedBy);
        return true;
    }

    /// <summary>
    /// The tenant's audit log is where its admins review membership changes, so a seat written by
    /// activation or by a first sign-in shows up there like one written by an admin. Fail-soft: the
    /// row is already written, and a lost audit line must not fail a sign-in.
    /// </summary>
    private async Task RecordSeatAsync(string tenantId, string upn, string addedBy)
    {
        if (_auditRepo == null)
            return;

        try
        {
            await _auditRepo.LogAuditEntryAsync(tenantId, "CREATE", AuditEntityTypes.TenantAdmin, upn, addedBy,
                new Dictionary<string, string>
                {
                    { "Role", Constants.TenantRoles.Admin },
                    { "CanManageBootstrapTokens", "False" },
                    { "PrincipalType", "User" },
                    { "Source", "first-admin seat" }
                });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audit entry for the first-admin seat of {Upn} in tenant {TenantId} was not written", upn, tenantId);
        }
    }

    /// <summary>
    /// Removes a user from Tenant Admins. False, with no side effect, when the tenant has no row for the UPN.
    /// </summary>
    public async Task<bool> RemoveTenantAdminAsync(string tenantId, string upn)
    {
        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();

        if (!await _adminRepo.RemoveTenantMemberAsync(tenantId, upn))
            return false;

        InvalidateMemberCache(tenantId, upn);
        await RevokePushDevicesAsync(tenantId, upn, "member_removed");

        _logger.LogInformation($"Removed Tenant Admin: {upn} from tenant {tenantId}");
        return true;
    }

    /// <summary>
    /// Disables (but does not delete) a Tenant Admin. False, with no side effect, when the tenant has no row for the UPN.
    /// </summary>
    public async Task<bool> DisableTenantAdminAsync(string tenantId, string upn)
    {
        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();

        if (!await _adminRepo.SetTenantMemberEnabledAsync(tenantId, upn, false))
            return false;

        InvalidateMemberCache(tenantId, upn);
        await RevokePushDevicesAsync(tenantId, upn, "member_disabled");

        _logger.LogInformation($"Disabled Tenant Admin: {upn} for tenant {tenantId}");
        return true;
    }

    /// <summary>
    /// Enables a Tenant Admin. False when the tenant has no row for the UPN.
    /// </summary>
    public async Task<bool> EnableTenantAdminAsync(string tenantId, string upn)
    {
        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();

        if (!await _adminRepo.SetTenantMemberEnabledAsync(tenantId, upn, true))
            return false;

        InvalidateMemberCache(tenantId, upn);

        _logger.LogInformation($"Enabled Tenant Admin: {upn} for tenant {tenantId}");
        return true;
    }

    /// <summary>
    /// Gets all Tenant Admins for a specific tenant
    /// </summary>
    public virtual async Task<List<TenantAdminRow>> GetTenantAdminsAsync(string tenantId)
    {
        SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

        tenantId = tenantId.ToLowerInvariant();

        var members = await _adminRepo.GetTenantMembersAsync(tenantId);

        _logger.LogInformation($"Retrieved {members.Count} Tenant Admins for tenant {tenantId}");

        return members.Select(m => new TenantAdminRow
        {
            TenantId = m.TenantId,
            Upn = m.Upn,
            IsEnabled = m.IsEnabled,
            AddedDate = m.AddedAt,
            AddedBy = m.AddedBy,
            Role = m.Role,
            CanManageBootstrapTokens = m.CanManageBootstrapTokens
        }).ToList();
    }

    // -----------------------------------------------------------------------
    // Role-aware methods (Admin / Operator / Viewer)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Gets the tri-state table membership for a user: whether a TenantAdmins row is absent,
    /// disabled, or enabled (with its role). The disabled/absent distinction is required by the
    /// Entra app-role resolver so a disabled row stays an explicit deny and is never silently
    /// re-authorized through an app-role claim. Only the enabled state is cached (see _cacheDuration).
    /// </summary>
    public virtual async Task<(TableMemberState State, MemberRoleInfo? Role)> GetTableMembershipAsync(string tenantId, string? upn)
    {
        var row = await ReadMembershipAsync(tenantId, upn);
        return (row.State, row.Role);
    }

    /// <summary>
    /// The caller-aware membership read every grant path uses (D-456). For a person reading their own row in
    /// the tenant their token was issued for, an unpinned row is pinned to the caller's object id first, and a
    /// row pinned to another account reads as absent (the Entra app-role claim then decides, like for a person
    /// without a row) unless the pin runs in shadow mode. Application keys, view-as and any other partition
    /// read as before: no pin, no comparison.
    /// </summary>
    public virtual async Task<MemberLookup> GetTableMembershipAsync(string tenantId, string? upn, AdminIdentity? caller)
    {
        var row = await ReadMembershipAsync(tenantId, upn);
        if (row.State == TableMemberState.NotPresent || !PinApplies(tenantId, upn, caller))
            return new MemberLookup(row.State, row.Role, false);
        return await ApplyPinAsync(tenantId.ToLowerInvariant(), upn!.ToLowerInvariant(), row, caller!);
    }

    /// <summary>
    /// The caller's table membership and whether the tenant has any member row at all (disabled and
    /// application rows included), both from ONE uncached partition read. auth/me decides the first-user
    /// auto-admin from these two facts; read apart they disagree right after activation promotes the
    /// onboarding member, and the new admin is answered as a roleless user. Never cache this: a cached
    /// "no members" would make the next person who signs in the tenant's admin. The caller's row follows the
    /// same pin rule as <see cref="GetTableMembershipAsync(string, string, AdminIdentity)"/>; a row of another
    /// account still counts as a member row of the tenant.
    /// </summary>
    public virtual async Task<(TableMemberState State, MemberRoleInfo? Role, bool TenantHasMembers, bool BoundToOtherAccount)> GetMembershipSnapshotAsync(
        string tenantId, string upn, AdminIdentity? caller)
    {
        SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));

        var members = await _adminRepo.GetTenantMembersAsync(tenantId);
        var row = ToRow(members.FirstOrDefault(m => string.Equals(m.Upn, upn, StringComparison.OrdinalIgnoreCase)));
        var lookup = row.State == TableMemberState.NotPresent || !PinApplies(tenantId, upn, caller)
            ? new MemberLookup(row.State, row.Role, false)
            : await ApplyPinAsync(tenantId.ToLowerInvariant(), upn.ToLowerInvariant(), row, caller!);
        return (lookup.State, lookup.Role, members.Count > 0, lookup.BoundToOtherAccount);
    }

    /// <summary>The row as cached: only an enabled membership is kept (see the cache note at the top).</summary>
    private async Task<MemberRow> ReadMembershipAsync(string tenantId, string? upn)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(upn))
            return MemberRow.Absent;

        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();

        var cacheKey = PrincipalCacheKeys.MemberState(tenantId, upn);
        if (_cache.TryGetValue<MemberRow>(cacheKey, out var cached) && cached != null)
            return cached;

        var row = ToRow(await _adminRepo.GetTenantMemberAsync(tenantId, upn));
        if (row.State == TableMemberState.Enabled)
            _cache.Set(cacheKey, row, _cacheDuration);
        return row;
    }

    /// <summary>
    /// The pin is about the caller's own row in the tenant the token was issued for: never an application
    /// key, never another person's row, never another partition (a Global Admin's view-as reads the viewed
    /// tenant, where the same UPN may be someone else's guest entry).
    /// </summary>
    private static bool PinApplies(string tenantId, string? upn, AdminIdentity? caller)
        => caller != null
           && !caller.IsApplication
           && !string.IsNullOrWhiteSpace(upn)
           && !Constants.PrincipalKeys.IsApplication(upn)
           && string.Equals(upn, caller.Upn, StringComparison.OrdinalIgnoreCase)
           && string.Equals(tenantId, caller.TenantId, StringComparison.OrdinalIgnoreCase);

    private async Task<MemberLookup> ApplyPinAsync(string tenantId, string upn, MemberRow row, AdminIdentity caller)
    {
        if (string.IsNullOrEmpty(row.ObjectId))
        {
            // First sign-in under this row: pin it (also a disabled one, so its deny follows the account).
            // Compare against what was stored, so a concurrent pin by another account is never taken for ours.
            var stored = await _adminRepo.TryPinTenantMemberObjectIdAsync(tenantId, upn, caller.ObjectId);
            InvalidateMemberCache(tenantId, upn);
            if (stored == null)
                return new MemberLookup(TableMemberState.NotPresent, null, false);
            row = ToRow(stored);
        }

        if (_pin == null || _pin.Admits(tenantId, upn, row.ObjectId, caller.ObjectId))
            return new MemberLookup(row.State, row.Role, false);
        return new MemberLookup(TableMemberState.NotPresent, null, true);
    }

    private static MemberRow ToRow(TenantMember? member)
    {
        if (member == null)
            return MemberRow.Absent;
        if (!member.IsEnabled)
            return new MemberRow(TableMemberState.Disabled, null, member.ObjectId);
        return new MemberRow(TableMemberState.Enabled, new MemberRoleInfo
        {
            Role = member.Role ?? Constants.TenantRoles.Admin,
            CanManageBootstrapTokens = member.CanManageBootstrapTokens
        }, member.ObjectId);
    }

    private sealed record MemberRow(TableMemberState State, MemberRoleInfo? Role, string? ObjectId)
    {
        public static readonly MemberRow Absent = new(TableMemberState.NotPresent, null, null);
    }

    /// <summary>
    /// Adds a tenant member with a specific role.
    /// </summary>
    public async Task<TenantAdminRow> AddTenantMemberAsync(string tenantId, string upn, string addedBy, string role, bool canManageBootstrapTokens = false)
    {
        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();
        addedBy = addedBy.ToLowerInvariant();

        await _adminRepo.AddTenantMemberAsync(tenantId, upn, addedBy, role, canManageBootstrapTokens);

        InvalidateMemberCache(tenantId, upn);

        _logger.LogInformation("Added tenant member: {Upn} with role {Role} to tenant {TenantId} by {AddedBy}", upn, role, tenantId, addedBy);

        return new TenantAdminRow
        {
            TenantId = tenantId,
            Upn = upn,
            IsEnabled = true,
            AddedDate = DateTime.UtcNow,
            AddedBy = addedBy,
            Role = role,
            CanManageBootstrapTokens = canManageBootstrapTokens
        };
    }

    /// <summary>
    /// Updates role and permissions for an existing tenant member.
    /// </summary>
    public async Task<bool> UpdateMemberPermissionsAsync(string tenantId, string upn, string role, bool canManageBootstrapTokens)
    {
        tenantId = tenantId.ToLowerInvariant();
        upn = upn.ToLowerInvariant();

        var result = await _adminRepo.UpdateMemberPermissionsAsync(tenantId, upn, role, canManageBootstrapTokens);

        if (result)
        {
            InvalidateMemberCache(tenantId, upn);
            if (role != Constants.TenantRoles.Admin && role != Constants.TenantRoles.Operator)
                await RevokePushDevicesAsync(tenantId, upn, "role_lost");
            _logger.LogInformation("Updated member permissions: {Upn} -> role={Role}, canManageBootstrap={CanManageBootstrap} in tenant {TenantId}", upn, role, canManageBootstrapTokens, tenantId);
        }

        return result;
    }

    /// <summary>
    /// Drops this process's cached membership of a user (other instances expire on their own).
    /// </summary>
    private void InvalidateMemberCache(string tenantId, string upn)
    {
        _cache.Remove(PrincipalCacheKeys.MemberState(tenantId, upn));
    }
}

/// <summary>
/// Entity representing a tenant member (Admin, Operator, or Viewer) in Table Storage.
/// Stored in the TenantAdmins table for backward compatibility.
/// </summary>
public class TenantAdminEntity : ITableEntity
{
    public string PartitionKey { get; set; } = string.Empty; // TenantId (lowercase)
    public string RowKey { get; set; } = string.Empty; // UPN in lowercase
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    /// <summary>
    /// Tenant ID (lowercase)
    /// </summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>
    /// User Principal Name (lowercase)
    /// </summary>
    public string Upn { get; set; } = string.Empty;

    /// <summary>
    /// Whether this member is currently enabled
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// When this member was added
    /// </summary>
    public DateTime AddedDate { get; set; }

    /// <summary>
    /// UPN of the admin who added this user
    /// </summary>
    public string AddedBy { get; set; } = string.Empty;

    /// <summary>
    /// Role: "Admin", "Operator", "Viewer".
    /// Null is treated as "Admin" for backward compatibility with existing entities.
    /// </summary>
    public string? Role { get; set; }

    /// <summary>
    /// Whether this Operator can manage bootstrap tokens.
    /// Only relevant for the Operator role.
    /// </summary>
    public bool CanManageBootstrapTokens { get; set; }

    // D-456. All nullable on purpose: a merge omits null columns, so the read-modify-write paths
    // (role and enabled changes, ETag.All) never write an empty value over a concurrent pin.

    /// <summary>Entra object id of the account the row belongs to, pinned on its first sign-in in this tenant. Null while unpinned.</summary>
    public string? ObjectId { get; set; }

    /// <summary>When the object id was pinned.</summary>
    public DateTime? ObjectIdPinnedDate { get; set; }

    /// <summary>The UPN this row was moved from when the account's UPN changed in Entra.</summary>
    public string? RenamedFrom { get; set; }

    /// <summary>When the row last took part in a UPN move (the rename brake reads it).</summary>
    public DateTime? RenamedAt { get; set; }
}

/// <summary>
/// Role information for a tenant member.
/// </summary>
public class MemberRoleInfo
{
    public string Role { get; set; } = Constants.TenantRoles.Admin;
    public bool CanManageBootstrapTokens { get; set; }
}

/// <summary>
/// A caller-aware member read (D-456): the row's state and role as they apply to this caller, and whether
/// the row belongs to another account (it then reads as absent while the member pin is enforced).
/// </summary>
public readonly record struct MemberLookup(TableMemberState State, MemberRoleInfo? Role, bool BoundToOtherAccount);
