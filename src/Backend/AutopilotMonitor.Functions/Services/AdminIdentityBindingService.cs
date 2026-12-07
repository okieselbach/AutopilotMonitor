using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared.DataAccess;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Single choke-point that decides whether a caller's <see cref="AdminIdentity"/> IS the identity a
/// cross-tenant-role UPN was granted for. Both role services (<see cref="GlobalAdminService"/> and
/// <see cref="DelegatedAdminService"/>) consult it BEFORE resolving any role row, so a token from a foreign
/// tenant — or from a different account inside the home tenant — that merely carries a matching UPN string
/// resolves no platform or delegated role at all.
/// <para>
/// Binding model: <c>TenantId</c> is mandatory at grant time (the operator states which tenant the person is
/// homed in). <c>ObjectId</c> is either supplied at grant time or <b>pinned on the first sign-in from the bound
/// tenant</b> and enforced from then on; a later token with the same UPN and tid but a different oid (the UPN
/// re-assigned to another account) is refused until an operator explicitly rebinds. No binding at all ⇒ no role.
/// The first sign-in counts only with a token issued after the binding's last write (D-462), so an account that held
/// the UPN before a grant or a rebind cannot pin it with the token it still has. And it counts only for a member of the
/// bound tenant: an account its token does not show to be one (a guest, another identity provider) never pins.
/// </para>
/// <para>
/// Lifecycle (D-458): a binding exists exactly as long as its UPN holds a cross-tenant row. A grant creates it, the
/// removal of the last row deletes it, and the maintenance run (every two hours) removes whatever escaped both (a
/// binding without rows, rows without a binding).
/// </para>
/// <para>
/// Every non-match is logged at Warning (the one level the worker forwards to App Insights) with the reason,
/// because each one is either an attack signal or an operator action item. Matches are silent.
/// </para>
/// </summary>
public class AdminIdentityBindingService
{
    private readonly IAdminRepository _adminRepo;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AdminIdentityBindingService> _logger;
    // Same short per-process TTL as the role caches (see GlobalAdminService): a rebind/removal on one
    // scaled-out instance converges on the others within seconds. A single point-read per miss.
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>Cached stand-in for "no binding row" so a negative lookup is not re-read on every request.</summary>
    private static readonly AdminIdentityBinding NoBindingSentinel = new();

    public AdminIdentityBindingService(
        IAdminRepository adminRepo,
        IMemoryCache cache,
        ILogger<AdminIdentityBindingService> logger)
    {
        _adminRepo = adminRepo;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>True iff the caller's validated identity matches the binding stored for its UPN; see <see cref="CheckAsync"/>.</summary>
    public virtual async Task<bool> IsBoundAsync(AdminIdentity? identity)
        => await CheckAsync(identity) == IdentityBindingCheck.Bound;

    /// <summary>
    /// Whether the caller's validated identity matches the binding stored for its UPN. Pins the object id on the first
    /// matching sign-in from the bound tenant (and then verifies against what was actually stored, so a concurrent pin by
    /// another account can never be mistaken for one's own).
    /// <para>
    /// A person pins only with a token issued after the binding's last write (D-462): an older token may belong to whoever
    /// held the UPN before a grant or a rebind, so it gets <see cref="IdentityBindingCheck.AwaitsFreshToken"/> and nothing
    /// else. The cached binding answers an old token without a storage read; the pin itself judges the row it reads. An
    /// identity without a token behind it (rebuilt from stored data) never pins. An application's client id never
    /// passes to someone else, so its token pins whenever it was issued.
    /// </para>
    /// <para>
    /// A caller its token does not show to be a member of the bound tenant (a guest, another identity provider) never
    /// pins either: the name of a binding nobody pinned belongs to a member of the tenant its domain belongs to. Such an
    /// account gets a role only from a binding an operator pinned to its object id.
    /// </para>
    /// </summary>
    public virtual async Task<IdentityBindingCheck> CheckAsync(AdminIdentity? identity)
    {
        if (identity == null)
            return IdentityBindingCheck.NotBound;

        var binding = await GetCachedBindingAsync(identity.Upn);
        if (binding == null)
        {
            _logger.LogWarning("[IdentityBinding] {Upn} holds no identity binding — no cross-tenant role resolved (tid={TenantId})",
                identity.Upn, identity.TenantId);
            return IdentityBindingCheck.NotBound;
        }

        if (!string.Equals(binding.TenantId, identity.TenantId, StringComparison.OrdinalIgnoreCase))
            return TenantMismatch(identity, binding);

        if (!binding.IsObjectIdPinned)
        {
            if (identity.IssuedAtUtc is not { } issuedAt)
                return IdentityBindingCheck.NotBound;
            if (identity.MayBeExternal)
                return ExternalIdentity(identity);
            if (!identity.IsApplication && !TokenFreshness.IssuedAfter(issuedAt, binding.WrittenAt))
                return AwaitsFreshToken(identity, binding);

            // First sign-in from the bound tenant: pin. The repository only pins onto an unpinned row homed
            // in this tenant and returns the stored row afterwards — verify against THAT, not our intent.
            var stored = identity.IsApplication
                ? await _adminRepo.TryPinIdentityObjectIdAsync(identity.Upn, identity.TenantId, identity.ObjectId)
                : await _adminRepo.TryPinOnSignInAsync(identity.Upn, identity.TenantId, identity.ObjectId, issuedAt);
            _cache.Remove(CacheKey(identity.Upn));
            if (stored == null)
                return IdentityBindingCheck.NotBound;
            // The stored row decides from here on, its tenant first: a rebind this instance's cache had not seen yet may
            // have moved it to another tenant, even with an object id that happens to be the caller's.
            if (!string.Equals(stored.TenantId, identity.TenantId, StringComparison.OrdinalIgnoreCase))
                return TenantMismatch(identity, stored);
            if (string.Equals(stored.ObjectId, identity.ObjectId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("[IdentityBinding] Pinned object id for {Upn} on first sign-in from bound tenant {TenantId}",
                    identity.Upn, identity.TenantId);
                return IdentityBindingCheck.Bound;
            }
            // Still unpinned: the repository judged the stored row and the token does not follow its last write (a grant,
            // a grant's stamp or a rebind this instance's cache had not seen yet).
            if (!stored.IsObjectIdPinned)
                return AwaitsFreshToken(identity, stored);
            binding = stored;
        }

        if (!string.Equals(binding.ObjectId, identity.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[IdentityBinding] OBJECT-ID MISMATCH for {Upn} in tenant {TenantId}: token oid={TokenObjectId} bound oid={BoundObjectId} — no cross-tenant role resolved (rebind required if the account was legitimately re-created)",
                identity.Upn, identity.TenantId, identity.ObjectId, binding.ObjectId);
            return IdentityBindingCheck.NotBound;
        }

        return IdentityBindingCheck.Bound;
    }

    /// <summary>
    /// Whether the caller's own binding waits for a newer token (D-462): an unpinned binding of the caller's UPN, homed in
    /// the caller's tenant, and a person token issued before the binding's last write. A client that fetches a new token
    /// gets the roles behind it, so <c>auth/me</c>, <c>auth/mcp</c> and the portal's view-as admission answer 401 and
    /// their clients fetch one.
    /// <para>
    /// For everyone else one cached read and nothing more. For an unpinned binding of the caller's tenant the answer is
    /// <see cref="CheckAsync"/>'s own verdict: it judges the stored row and pins it for a token that follows the row's last
    /// write, so the 401 and the roles resolved behind it never disagree, also when the cached row is older than the stored
    /// one or a grant's stamp lands during the pin. The old token is reported with the throttled Warning of
    /// <see cref="CheckAsync"/>, because that 401 is often the only place it shows (an account with nothing but an MCP row).
    /// </para>
    /// </summary>
    public virtual async Task<bool> AwaitsFreshTokenAsync(AdminIdentity? identity)
    {
        if (identity == null || identity.IsApplication || identity.IssuedAtUtc == null)
            return false;
        var binding = await GetCachedBindingAsync(identity.Upn);
        if (binding == null || binding.IsObjectIdPinned
            || !string.Equals(binding.TenantId, identity.TenantId, StringComparison.OrdinalIgnoreCase))
            return false;
        return await CheckAsync(identity) == IdentityBindingCheck.AwaitsFreshToken;
    }

    /// <summary>
    /// One Warning per account, UPN and reason per window on this instance: a token that may not pin repeats on every
    /// request.
    /// </summary>
    internal static readonly TimeSpan RefusedPinLogWindow = TimeSpan.FromMinutes(15);

    private IdentityBindingCheck AwaitsFreshToken(AdminIdentity identity, AdminIdentityBinding binding)
    {
        if (FirstRefusedPinInWindow("stale-token", identity))
        {
            // Every account granted a role sees this once, with the token it held before the grant; the portal and the MCP
            // client fetch a new one right away. An account the UPN no longer belongs to never gets past it.
            _logger.LogWarning("[IdentityBinding] STALE TOKEN for {Upn} in tenant {TenantId}: oid={TokenObjectId} issued {IssuedAt:o}, unpinned binding written {WrittenAt:o} — no pin, no cross-tenant role until a newer token",
                identity.Upn, identity.TenantId, identity.ObjectId, identity.IssuedAtUtc, binding.WrittenAt);
        }
        return IdentityBindingCheck.AwaitsFreshToken;
    }

    private IdentityBindingCheck TenantMismatch(AdminIdentity identity, AdminIdentityBinding binding)
    {
        _logger.LogWarning("[IdentityBinding] TENANT MISMATCH for {Upn}: token tid={TokenTenantId} bound tid={BoundTenantId} — no cross-tenant role resolved",
            identity.Upn, identity.TenantId, binding.TenantId);
        return IdentityBindingCheck.NotBound;
    }

    private IdentityBindingCheck ExternalIdentity(AdminIdentity identity)
    {
        if (FirstRefusedPinInWindow("external", identity))
        {
            // A guest of the bound tenant, or an account another identity provider signed in. Not reported again within the
            // window: its token says the same on every request.
            _logger.LogWarning("[IdentityBinding] EXTERNAL IDENTITY for {Upn} in tenant {TenantId}: the token of oid={TokenObjectId} does not show a member of that tenant ({ExternalSignal}) — no pin, no cross-tenant role (an operator binds such an account by tenant id and object id)",
                identity.Upn, identity.TenantId, identity.ObjectId, identity.Token?.ExternalSignal);
        }
        return IdentityBindingCheck.NotBound;
    }

    private bool FirstRefusedPinInWindow(string reason, AdminIdentity identity)
    {
        var key = $"identity-binding-{reason}:{identity.Upn}:{identity.TenantId}:{identity.ObjectId}";
        if (_cache.TryGetValue(key, out _))
            return false;
        _cache.Set(key, true, RefusedPinLogWindow);
        return true;
    }

    /// <summary>
    /// Creates the binding a grant requires before the grant writes its row, or keeps a compatible one (D-122, D-458).
    /// <list type="bullet">
    /// <item>No binding: created, pinned only to an object id the operator supplied. The sign-in history never pins, it
    /// may name a previous holder of the UPN; the current holder pins on its first sign-in. Rows the UPN still holds
    /// without a binding refuse the grant instead of being unlocked for whoever signs in next.</item>
    /// <item>Another tenant, or another pinned object id than the supplied one: refused, that is an explicit, audited
    /// <see cref="RebindAsync"/>.</item>
    /// <item>Pinned while the newest sign-in under the UPN (<paramref name="signIn"/>) came from another account after the
    /// pin: refused, the name has most likely changed hands. A sign-in from before the pin says nothing; the pin is the
    /// newer fact (an operator's rebind, or the account's own move to this UPN).</item>
    /// <item>Unpinned with a supplied object id: pinned to it, conditionally.</item>
    /// </list>
    /// Refusals throw <see cref="IdentityBindingConflictException"/> (HTTP 409).
    /// </summary>
    public virtual async Task<AdminIdentityBinding> EnsureBoundAsync(string upn, string tenantId, string? objectId, string boundBy,
        SignInHint? signIn = null)
    {
        upn = upn.ToLowerInvariant();
        tenantId = tenantId.ToLowerInvariant();
        objectId = NormalizeId(objectId);

        // Insert-only creation and a conditional pin (D-456): a grant never overwrites a binding another writer
        // made in the meantime (the UPN-change move creates bindings too), it re-reads and checks against it.
        var existing = await _adminRepo.GetIdentityBindingAsync(upn);
        if (existing == null)
        {
            // A binding makes every cross-tenant row of the UPN usable: rows standing without one are leftovers this
            // grant must not hand to the next sign-in (D-458).
            var leftovers = await _adminRepo.GetCrossTenantRowTablesAsync(upn);
            if (leftovers.Count > 0)
                throw new IdentityBindingConflictException(
                    $"{upn} still holds role rows without an identity binding ({string.Join(", ", leftovers)}); remove them first, or wait for the maintenance run to remove them within a few hours");
            if (await _adminRepo.TryAddIdentityBindingAsync(upn, tenantId, objectId, boundBy))
            {
                _cache.Remove(CacheKey(upn));
                // Warning on purpose, the level that reaches App Insights: from now on this name resolves cross-tenant
                // roles for an account of this tenant, and not every grant leaves another trail of it.
                _logger.LogWarning("[IdentityBinding] NEW BINDING for {Upn}: tenant {TenantId}, object id {ObjectId}, by {BoundBy}",
                    upn, tenantId, objectId ?? UnpinnedInLogs, boundBy);
                return (await _adminRepo.GetIdentityBindingAsync(upn))!;
            }
            existing = await _adminRepo.GetIdentityBindingAsync(upn)
                ?? throw new IdentityBindingConflictException($"{upn} changed its binding during the grant; try again");
        }

        if (!string.Equals(existing.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            throw new IdentityBindingConflictException(existing.IsObjectIdPinned
                // The pin is named so that nobody rebinds an account an operator bound on purpose (a guest, bound by tenant
                // id and object id) just because the name's domain belongs to another tenant.
                ? $"{upn} is bound to the account with object id {existing.ObjectId} in tenant {existing.TenantId}, not to tenant {tenantId}. To grant to that account, state its tenant id and object id; a rebind hands the name and every role under it to another account"
                : $"{upn} is already bound to tenant {existing.TenantId}; rebind explicitly to move it to {tenantId}");
        if (objectId != null && existing.IsObjectIdPinned
            && !string.Equals(existing.ObjectId, objectId, StringComparison.OrdinalIgnoreCase))
            throw new IdentityBindingConflictException(
                $"{upn} is already pinned to a different object id; rebind explicitly to replace it");
        if (objectId == null && existing.IsObjectIdPinned && signIn != null
            && !string.Equals(existing.ObjectId, signIn.ObjectId, StringComparison.OrdinalIgnoreCase)
            && (existing.ObjectIdPinnedAt is not { } pinnedAt || signIn.At > pinnedAt))
            throw new IdentityBindingConflictException(
                $"{upn} is bound to another account than the one that signed in with it last; the name may have changed hands, rebind explicitly");

        if (objectId == null || existing.IsObjectIdPinned)
            return existing;

        // Compatible upgrade: same tenant, previously unpinned, object id now supplied. The repository pins only
        // onto a still-unpinned binding of this tenant; whatever won a concurrent pin is what we compare.
        var stored = await _adminRepo.TryPinIdentityObjectIdAsync(upn, tenantId, objectId);
        _cache.Remove(CacheKey(upn));
        if (stored == null || !string.Equals(stored.ObjectId, objectId, StringComparison.OrdinalIgnoreCase))
            throw new IdentityBindingConflictException(
                $"{upn} was pinned to a different object id during the grant; rebind explicitly to replace it");
        return stored;
    }

    /// <summary>Replaces the binding unconditionally (operator rebind: tenant move, or re-pin after UPN re-assignment).</summary>
    public virtual async Task<AdminIdentityBinding> RebindAsync(string upn, string tenantId, string? objectId, string boundBy)
    {
        upn = upn.ToLowerInvariant();
        await _adminRepo.UpsertIdentityBindingAsync(upn, tenantId, objectId, boundBy);
        _cache.Remove(CacheKey(upn));
        return (await _adminRepo.GetIdentityBindingAsync(upn))!;
    }

    /// <summary>
    /// After a grant wrote its row: writes to the binding, so a concurrent release of the UPN's last other row that
    /// counted the rows before this one existed fails its conditional delete. When the release won instead, the binding
    /// is created again (pinned only to a supplied object id), so the row never stands without one (D-458).
    /// </summary>
    public virtual async Task EnsureStillBoundAsync(string upn, string tenantId, string? objectId, string boundBy)
    {
        upn = upn.ToLowerInvariant();
        if (!await _adminRepo.TouchIdentityBindingAsync(upn)
            && await _adminRepo.TryAddIdentityBindingAsync(upn, tenantId.ToLowerInvariant(), NormalizeId(objectId), boundBy))
            _logger.LogWarning("[IdentityBinding] Created the binding of {Upn} again: it was released while a grant wrote its row", upn);
        // The stamp is a write too: an unpinned binding now waits for a token issued after it (D-462).
        _cache.Remove(CacheKey(upn));
    }

    /// <summary>
    /// After a cross-tenant row was removed: deletes the UPN's binding when no such row is left. A binding lives exactly
    /// as long as its UPN holds a cross-tenant role, so a later grant never attaches to the pin of an account that may
    /// have left the name (D-458).
    /// </summary>
    public virtual async Task ReleaseIfUnusedAsync(string upn)
    {
        upn = upn.ToLowerInvariant();
        if (!await _adminRepo.RemoveIdentityBindingIfUnusedAsync(upn, writtenBefore: null))
            return;
        _cache.Remove(CacheKey(upn));
        _logger.LogInformation("[IdentityBinding] Released the binding of {Upn}: its last cross-tenant role was removed", upn);
    }

    /// <summary>What a log line says in place of an object id nobody stated: the first sign-in from the bound tenant pins it.</summary>
    private const string UnpinnedInLogs = "(not pinned yet)";

    /// <summary>A leftover younger than this is left alone: it may be a grant or a removal still in flight.</summary>
    internal static readonly TimeSpan LeftoverMinAge = TimeSpan.FromHours(1);

    /// <summary>
    /// The safety net of the binding lifecycle, run by the maintenance every two hours (D-458): deletes bindings without
    /// a cross-tenant row and cross-tenant rows without a binding, each last written more than <see cref="LeftoverMinAge"/>
    /// before <paramref name="now"/>, and logs every one at Warning. It catches what the release on removal cannot see: an
    /// offboarded home tenant (its bindings are wiped, the rows stayed), hand edits, restores. Returns how many it removed.
    /// </summary>
    public async Task<int> RemoveLeftoversAsync(DateTimeOffset now)
    {
        var before = now - LeftoverMinAge;
        var removed = 0;
        foreach (var binding in await _adminRepo.GetAllIdentityBindingsAsync())
        {
            if (!await _adminRepo.RemoveIdentityBindingIfUnusedAsync(binding.Upn, before))
                continue;
            _cache.Remove(CacheKey(binding.Upn));
            _logger.LogWarning("[IdentityBinding] Removed the binding of {Upn} (home tenant {TenantId}): it guarded no role",
                binding.Upn, binding.TenantId);
            removed++;
        }
        foreach (var row in await _adminRepo.RemoveRowsWithoutBindingAsync(before))
        {
            _logger.LogWarning("[IdentityBinding] Removed {Row}: a role row without an identity binding", row);
            removed++;
        }
        return removed;
    }

    public virtual Task<AdminIdentityBinding?> GetAsync(string upn) => _adminRepo.GetIdentityBindingAsync(upn.ToLowerInvariant());

    public Task<List<AdminIdentityBinding>> GetAllAsync() => _adminRepo.GetAllIdentityBindingsAsync();

    private async Task<AdminIdentityBinding?> GetCachedBindingAsync(string upn)
    {
        var key = CacheKey(upn);
        if (_cache.TryGetValue<AdminIdentityBinding>(key, out var cached) && cached != null)
            return ReferenceEquals(cached, NoBindingSentinel) ? null : cached;

        var binding = await _adminRepo.GetIdentityBindingAsync(upn);
        _cache.Set(key, binding ?? NoBindingSentinel, _cacheDuration);
        return binding;
    }

    private static string CacheKey(string upn) => PrincipalCacheKeys.IdentityBinding(upn);

    private static string? NormalizeId(string? objectId) => string.IsNullOrWhiteSpace(objectId) ? null : objectId.Trim().ToLowerInvariant();
}

/// <summary>The verdict of <see cref="AdminIdentityBindingService.CheckAsync"/>.</summary>
public enum IdentityBindingCheck
{
    /// <summary>No binding, another tenant, another pinned account, or no token behind the identity: no cross-tenant role.</summary>
    NotBound,

    /// <summary>The caller IS the identity the binding names (pinned to it now, or before).</summary>
    Bound,

    /// <summary>
    /// The binding is unpinned in the caller's tenant and the caller's token predates its last write (D-462): no role until a
    /// newer token, but a deny the binding guards (a disabled MCP row) still holds.
    /// </summary>
    AwaitsFreshToken,
}

/// <summary>A grant tried to bind a UPN that is already bound to a different tenant / object id (⇒ HTTP 409).</summary>
public sealed class IdentityBindingConflictException : InvalidOperationException
{
    public IdentityBindingConflictException(string message) : base(message) { }
}

/// <summary>
/// Row of <see cref="Shared.Constants.TableNames.AdminIdentityBindings"/>: PK = <see cref="Partition"/>, RK = UPN (lowercase).
/// </summary>
public class AdminIdentityBindingEntity : ITableEntity
{
    public const string Partition = "Bindings";

    public string PartitionKey { get; set; } = Partition;
    public string RowKey { get; set; } = string.Empty; // UPN (lowercase)
    public DateTimeOffset? Timestamp { get; set; }
    public Azure.ETag ETag { get; set; }

    /// <summary>The bound UPN (lowercase) — denormalized copy of RowKey.</summary>
    public string Upn { get; set; } = string.Empty;

    /// <summary>The admin's HOME Entra tenant id (lowercase). Offboarding that tenant purges the row (TenantId property wipe).</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>The admin's Entra object id (lowercase); empty until pinned.</summary>
    public string ObjectId { get; set; } = string.Empty;

    /// <summary>UPN of the operator who created/replaced the binding ("Initial Setup" for the seed).</summary>
    public string BoundBy { get; set; } = string.Empty;

    public DateTime BoundDate { get; set; }

    /// <summary>Nullable on purpose: unpinned rows omit it (a default DateTime is below the Edm minimum and would fail the write).</summary>
    public DateTime? ObjectIdPinnedDate { get; set; }

    // D-456: declared so the pin's read-then-Replace keeps them; a rebind (fresh Replace) drops them.

    /// <summary>The UPN this binding was moved from when the account's UPN changed in Entra.</summary>
    public string? RenamedFrom { get; set; }

    /// <summary>When the binding last took part in a UPN move (the rename brake reads it).</summary>
    public DateTime? RenamedAt { get; set; }

    /// <summary>When a grant last wrote a role row behind this binding (D-458): the write a concurrent release loses to.</summary>
    public DateTime? LastGrantedAt { get; set; }
}
