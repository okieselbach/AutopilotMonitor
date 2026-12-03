using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Service for managing Global Admin permissions
/// Global Admins can access cross-tenant data and perform platform-wide operations.
/// <para>
/// Role RESOLUTION is keyed on the caller's full <see cref="AdminIdentity"/>, never on the UPN string alone:
/// the GlobalAdmins row is looked up by UPN, but it confers the role only when the caller's validated JWT
/// tid + oid match the UPN's <see cref="AdminIdentityBinding"/> (see <see cref="AdminIdentityBindingService"/>).
/// The API accepts tokens from any Entra tenant, and upn/preferred_username are mutable — a foreign-tenant
/// token with a matching UPN must resolve to no role.
/// </para>
/// </summary>
public class GlobalAdminService
{
    private readonly IAdminRepository _adminRepo;
    private readonly AdminIdentityBindingService _bindings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<GlobalAdminService> _logger;
    // Per-process cache: on scaled-out Flex Consumption, the _cache.Remove on add/remove/disable
    // only clears the mutating instance, so other instances serve a stale global role until expiry.
    // A short TTL caps that cross-instance window so a granted/revoked GlobalAdmin or GlobalReader
    // role self-heals in seconds. The lookup is a single Table Storage point-read. Do NOT raise this
    // back to minutes "for performance" — it reintroduces the role flip-flop (see TenantAdminsService).
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

    // Sentinel stored in the role cache to represent "no global role" (row missing or disabled).
    // Lets us distinguish a cached negative from a cache miss without nullable boxing games.
    private const string NoRoleSentinel = "(none)";

    public GlobalAdminService(
        IAdminRepository adminRepo,
        AdminIdentityBindingService bindings,
        IMemoryCache cache,
        ILogger<GlobalAdminService> logger)
    {
        _adminRepo = adminRepo;
        _bindings = bindings;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// The container picks this (longest satisfiable) constructor; the four-argument one stays
    /// for the tests that mock the service with positional arguments (Moq does not fill optional
    /// parameters).
    /// </summary>
    public GlobalAdminService(
        IAdminRepository adminRepo,
        AdminIdentityBindingService bindings,
        IMemoryCache cache,
        ILogger<GlobalAdminService> logger,
        Push.IPushDeviceRevoker pushRevoker)
        : this(adminRepo, bindings, cache, logger)
    {
        _pushRevoker = pushRevoker;
    }

    private readonly Push.IPushDeviceRevoker? _pushRevoker;

    /// <summary>Role-loss hook (K6): a removed Global Admin loses the platform-scope push devices. Fail-soft.</summary>
    private Task RevokePushDevicesAsync(string upn, string reason)
        => _pushRevoker?.RevokeOwnerAsync(Notifications.NotificationScope.Platform, upn, reason) ?? Task.CompletedTask;

    /// <summary>
    /// Checks whether the caller is a Global Admin (the GlobalAdmin platform role, identity-bound).
    /// </summary>
    /// <param name="identity">The caller's validated identity; null (missing upn/tid/oid) ⇒ false.</param>
    public virtual async Task<bool> IsGlobalAdminAsync(AdminIdentity? identity)
    {
        // Single source of truth: GlobalAdmin == the GlobalAdmin platform role.
        return await GetGlobalRoleAsync(identity) == Constants.GlobalRoles.GlobalAdmin;
    }

    /// <summary>
    /// Resolves the caller's platform role: <see cref="Constants.GlobalRoles.GlobalAdmin"/>,
    /// <see cref="Constants.GlobalRoles.GlobalReader"/>, or <c>null</c> when the UPN has no enabled
    /// GlobalAdmins row OR the caller's tid/oid do not match the UPN's identity binding (fail-closed —
    /// an unbound row is inert). The row lookup is cached briefly (see _cacheDuration); the binding check
    /// runs only for UPNs that actually hold a row, so ordinary tenant users cost one cached read.
    /// </summary>
    public virtual async Task<string?> GetGlobalRoleAsync(AdminIdentity? identity)
    {
        if (identity == null)
        {
            _logger.LogDebug("GetGlobalRoleAsync: incomplete caller identity (upn/tid/oid)");
            return null;
        }

        // An application principal never holds a platform role (D-133): a GlobalAdmins row keyed
        // app:<client-id> is inert even if one were written. Tenant membership and delegation are the only
        // grant paths for a service. A person reached through a foreign client app is capped the same way.
        if (identity.IsCapped)
            return null;

        var role = await GetRowRoleAsync(identity.Upn);
        if (role == null)
            return null;

        return await _bindings.IsBoundAsync(identity) ? role : null;
    }

    /// <summary>The role the GlobalAdmins ROW carries for a UPN, ignoring identity binding. Cached briefly.</summary>
    private async Task<string?> GetRowRoleAsync(string upn)
    {
        var cacheKey = PrincipalCacheKeys.GlobalRole(upn);
        if (_cache.TryGetValue<string>(cacheKey, out var cached) && cached != null)
        {
            _logger.LogDebug("Global role check (from cache): {Upn} -> {Role}", upn, cached);
            return cached == NoRoleSentinel ? null : cached;
        }

        _logger.LogDebug("Querying repository for global role: {Upn}", upn);
        var role = await _adminRepo.GetGlobalRoleAsync(upn);

        _logger.LogDebug("Global role check result: {Upn} -> {Role}", upn, role ?? "(none)");

        _cache.Set(cacheKey, role ?? NoRoleSentinel, _cacheDuration);

        return role;
    }

    /// <summary>The 400 text for a platform role outside <see cref="Constants.GlobalRoles"/>.</summary>
    public const string RoleError = "Role must be GlobalAdmin or GlobalReader.";

    /// <summary>
    /// The platform role spelled as stored, matched case-insensitively against <see cref="Constants.GlobalRoles"/>;
    /// null for anything else, so only canonical values are ever written.
    /// </summary>
    public static string? CanonicalRole(string? role)
        => new[] { Constants.GlobalRoles.GlobalAdmin, Constants.GlobalRoles.GlobalReader }
            .FirstOrDefault(r => string.Equals(r, role?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Grants a platform role, binding the UPN to its home tenant (and object id, when known) FIRST —
    /// a role row without a binding is inert, and a binding conflict (UPN already homed elsewhere) aborts
    /// before any row is written. Never touches an existing row: changing a role is <see cref="SetRoleAsync"/>.
    /// </summary>
    /// <param name="upn">User Principal Name</param>
    /// <param name="addedBy">UPN of the admin who is adding this user</param>
    /// <param name="role">A canonical <see cref="Constants.GlobalRoles"/> value.</param>
    /// <param name="homeTenantId">The Entra tenant the person signs in from (JWT tid).</param>
    /// <param name="objectId">The person's Entra object id, or null to pin it on their first sign-in.</param>
    /// <param name="signIn">The newest sign-in under the UPN, a hint that never pins.</param>
    /// <returns>The new row; null when the UPN already holds a platform role row.</returns>
    /// <exception cref="IdentityBindingConflictException">The UPN is already bound to a different identity.</exception>
    public async Task<GlobalAdminRow?> AddGlobalAdminAsync(string upn, string addedBy, string role, string homeTenantId,
        string? objectId, SignInHint? signIn = null)
    {
        upn = upn.ToLowerInvariant();
        addedBy = addedBy.ToLowerInvariant();

        await _bindings.EnsureBoundAsync(upn, homeTenantId, objectId, addedBy, signIn);
        if (!await _adminRepo.AddGlobalAdminAsync(upn, addedBy, role))
            return null;
        await _bindings.EnsureStillBoundAsync(upn, homeTenantId, objectId, addedBy);

        // Invalidate cache
        _cache.Remove(PrincipalCacheKeys.GlobalRole(upn));

        return new GlobalAdminRow
        {
            Upn = upn,
            IsEnabled = true,
            AddedDate = DateTime.UtcNow,
            AddedBy = addedBy,
            Role = role
        };
    }

    /// <summary>
    /// Changes the platform role on the UPN's existing row; the row keeps its identity binding. A step down from
    /// GlobalAdmin revokes the platform push devices (platform push is GlobalAdmin only, D-279).
    /// </summary>
    /// <param name="role">A canonical <see cref="Constants.GlobalRoles"/> value.</param>
    /// <returns>The change, with an unchanged role when the row already carried <paramref name="role"/>; null when
    /// the UPN holds no platform role row.</returns>
    public async Task<PlatformRoleChange?> SetRoleAsync(string upn, string role)
    {
        upn = upn.ToLowerInvariant();

        // Read before the write: a failed read then leaves the role untouched instead of written without its side effects.
        var homeTenantId = await HomeTenantOfAsync(upn);
        var previous = await _adminRepo.SetGlobalRoleAsync(upn, role);
        if (previous == null)
            return null;

        var change = new PlatformRoleChange(upn, previous, role, homeTenantId);
        if (change.IsChange)
            _cache.Remove(PrincipalCacheKeys.GlobalRole(upn));
        if (change.LosesGlobalAdmin)
            await RevokePushDevicesAsync(upn, "global_admin_demoted");
        return change;
    }

    /// <summary>
    /// Removes a user's platform role row and, when it was the UPN's last cross-tenant role, the identity binding.
    /// </summary>
    /// <returns>The change, its home tenant read before the binding can go; null when the UPN holds no platform
    /// role row (nothing removed).</returns>
    public async Task<PlatformRoleChange?> RemoveGlobalAdminAsync(string upn)
    {
        upn = upn.ToLowerInvariant();

        var homeTenantId = await HomeTenantOfAsync(upn);
        var removedRole = await _adminRepo.RemoveGlobalAdminAsync(upn);
        if (removedRole == null)
            return null;

        // Invalidate cache
        _cache.Remove(PrincipalCacheKeys.GlobalRole(upn));
        await RevokePushDevicesAsync(upn, "global_admin_removed");
        await _bindings.ReleaseIfUnusedAsync(upn);
        return new PlatformRoleChange(upn, removedRole, Role: null, homeTenantId);
    }

    /// <summary>The tenant of the UPN's identity binding: the only tenant a platform role resolves under.</summary>
    private async Task<string?> HomeTenantOfAsync(string upn) => (await _bindings.GetAsync(upn))?.TenantId;

    /// <summary>
    /// Gets all Global Admins
    /// </summary>
    public async Task<List<GlobalAdminRow>> GetAllGlobalAdminsAsync()
    {
        var entries = await _adminRepo.GetAllGlobalAdminsAsync();

        return entries.Select(e => new GlobalAdminRow
        {
            Upn = e.Upn,
            IsEnabled = e.IsEnabled,
            AddedDate = e.AddedAt,
            AddedBy = e.AddedBy,
            Role = string.IsNullOrEmpty(e.Role) ? Constants.GlobalRoles.GlobalAdmin : e.Role
        }).ToList();
    }

    /// <summary>
    /// Clears the cache for all Global Admins
    /// Useful after bulk updates
    /// </summary>
    public void ClearCache()
    {
        // Note: IMemoryCache doesn't have a clear all method by default
        // In production, consider using a distributed cache with better cache invalidation
        // For now, cache entries will expire after _cacheDuration
    }
}

/// <summary>
/// One platform role change, for the trail and the role-loss side effects (D-461). <see cref="PreviousRole"/> null =
/// granted, <see cref="Role"/> null = removed. <see cref="HomeTenantId"/> = the tenant of the UPN's identity binding,
/// the only tenant the role resolves under; null when the row stood without one.
/// </summary>
public sealed record PlatformRoleChange(string Upn, string? PreviousRole, string? Role, string? HomeTenantId)
{
    public bool IsChange => PreviousRole != Role;

    /// <summary>The person held GlobalAdmin before and does not now: platform push and admin-tier streams must go.</summary>
    public bool LosesGlobalAdmin => PreviousRole == Constants.GlobalRoles.GlobalAdmin && Role != Constants.GlobalRoles.GlobalAdmin;
}

/// <summary>
/// Entity representing a Global Admin in Table Storage
/// </summary>
public class GlobalAdminEntity : ITableEntity
{
    /// <summary>The one partition of the GlobalAdmins table.</summary>
    public const string Partition = "GlobalAdmins";

    public string PartitionKey { get; set; } = Partition;
    public string RowKey { get; set; } = string.Empty; // UPN in lowercase
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    /// <summary>
    /// User Principal Name (lowercase)
    /// </summary>
    public string Upn { get; set; } = string.Empty;

    /// <summary>
    /// Whether this admin is currently enabled
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// When this admin was added
    /// </summary>
    public DateTime AddedDate { get; set; }

    /// <summary>
    /// UPN of the admin who added this user
    /// </summary>
    public string AddedBy { get; set; } = string.Empty;

    /// <summary>
    /// Platform role for this entry: <see cref="Constants.GlobalRoles.GlobalAdmin"/> (default) or
    /// <see cref="Constants.GlobalRoles.GlobalReader"/>. Empty/missing ⇒ GlobalAdmin (back-compat with
    /// rows created before the GlobalReader tier existed).
    /// </summary>
    public string Role { get; set; } = string.Empty;
}
