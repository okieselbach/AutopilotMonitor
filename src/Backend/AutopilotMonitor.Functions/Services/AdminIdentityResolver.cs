using System.Diagnostics.CodeAnalysis;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Decides which Entra tenant the identity binding of a name may live in. A person's binding lives in the tenant
/// Microsoft Entra names for the domain of the sign-in name (<see cref="IEntraDomainOwnerLookup"/>) and nowhere
/// else: a sign-in recorded under a name says which tenant issued a token carrying it, never whose name it is.
/// <para>
/// Two cases ask nobody. An application has no domain, so its tenant is the one stated. And an account stated in
/// full, tenant id and object id, leaves no "first sign-in under this name" that could take the binding.
/// </para>
/// </summary>
public class AdminIdentityResolver
{
    private readonly IMetricsRepository _metricsRepo;
    private readonly IEntraDomainOwnerLookup _domainOwners;
    private readonly ILogger<AdminIdentityResolver> _logger;

    public AdminIdentityResolver(
        IMetricsRepository metricsRepo,
        IEntraDomainOwnerLookup domainOwners,
        ILogger<AdminIdentityResolver> logger)
    {
        _metricsRepo = metricsRepo;
        _domainOwners = domainOwners;
        _logger = logger;
    }

    /// <summary>
    /// The identity a grant to <paramref name="key"/> binds, or why it binds none: <see cref="HomeTenantAsync"/> plus
    /// the newest sign-in under the name from that tenant, a hint that can refuse a grant but never pins (D-458).
    /// </summary>
    public async Task<BindingResolution> ResolveForGrantAsync(string key, string? homeTenantId, string? objectId)
    {
        var resolution = await HomeTenantAsync(key, homeTenantId, objectId);
        return resolution.Binds(out var identity, out _)
            ? BindingResolution.Of(identity with { SignIn = await SignInHintAsync(key, identity.TenantId) })
            : resolution;
    }

    /// <summary>
    /// The tenant a binding of <paramref name="key"/> may live in, or why it may live in none. Without a stated
    /// tenant it is the one Entra names; a stated tenant must be that one. The identity carries the ids in one
    /// notation (<see cref="CanonicalId"/>), the one to store. Not virtual on purpose: a test double replaces what
    /// Entra answers, never the rule.
    /// </summary>
    public async Task<BindingResolution> HomeTenantAsync(string key, string? homeTenantId, string? objectId)
    {
        homeTenantId = CanonicalId(homeTenantId);
        objectId = CanonicalId(objectId);

        if (homeTenantId != null && Constants.PrincipalKeys.IsApplication(key))
            return BindingResolution.Of(new GrantIdentity(homeTenantId, objectId, SignIn: null));

        if (homeTenantId != null && objectId != null)
        {
            // Warning on purpose: the one way a name is bound outside the tenant of its domain.
            _logger.LogWarning("[IdentityBinding] EXPLICIT ACCOUNT for {Key}: tenant {TenantId}, object id {ObjectId}, as stated by the caller. Microsoft Entra was not asked",
                key, homeTenantId, objectId);
            return BindingResolution.Of(new GrantIdentity(homeTenantId, objectId, SignIn: null));
        }

        var owner = await _domainOwners.LookupAsync(key);
        if (owner is not { Answer: EntraDomainOwnerAnswer.Tenant, TenantId: { } entraTenantId })
            return BindingResolution.Refused(new HomeTenantRefusal(
                owner.Answer == EntraDomainOwnerAnswer.NoTenant ? HomeTenantRefusalReason.NoTenant : HomeTenantRefusalReason.NoAnswer,
                homeTenantId, EntraTenantId: null));

        return homeTenantId == null || owner.Names(homeTenantId)
            ? BindingResolution.Of(new GrantIdentity(entraTenantId, objectId, SignIn: null))
            : BindingResolution.Refused(new HomeTenantRefusal(HomeTenantRefusalReason.OtherTenant, homeTenantId, entraTenantId));
    }

    /// <summary>
    /// The newest sign-in under <paramref name="upn"/> from <paramref name="tenantId"/>, or null when there is none: the
    /// hint a grant with a known home tenant checks an existing binding against (D-458).
    /// </summary>
    public virtual async Task<SignInHint?> SignInHintAsync(string upn, string tenantId)
    {
        var latest = (await _metricsRepo.GetSignInIdentitiesByUpnAsync(upn.ToLowerInvariant()))
            .Where(s => string.Equals(s.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.ObjectId))
            .OrderByDescending(s => s.LastLoginAt)
            .FirstOrDefault();
        return latest == null ? null : new SignInHint(latest.ObjectId.ToLowerInvariant(), latest.LastLoginAt);
    }

    /// <summary>
    /// A stated tenant or object id in the notation tokens carry it (lowercase, hyphenated), so two spellings of one
    /// id never count as two ids. Blank is absent; text that is no GUID stays as it is and matches no id.
    /// </summary>
    internal static string? CanonicalId(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : EntraAppRegistry.NormalizeClientId(id) ?? id.Trim().ToLowerInvariant();
}

/// <summary>
/// The identity a grant binds (D-458): the home tenant, the object id the operator supplied (the only one that may pin),
/// and the newest sign-in under the UPN (a hint that can refuse a grant, never pin).
/// </summary>
public sealed record GrantIdentity(string TenantId, string? ObjectId, SignInHint? SignIn);

/// <summary>
/// The newest sign-in under a UPN (D-458): which account, and when. A grant checks an existing pinned binding against
/// it, and it never pins: it may name a previous holder of the name.
/// </summary>
public sealed record SignInHint(string ObjectId, DateTime At);

/// <summary>Why a name is not bound to a tenant.</summary>
public enum HomeTenantRefusalReason
{
    /// <summary>Microsoft Entra gave no answer. The default value: an unknown reason reads as "try again", never as a tenant.</summary>
    NoAnswer = 0,

    /// <summary>Entra knows no tenant for the name's domain.</summary>
    NoTenant,

    /// <summary>Entra assigns the name's domain to another tenant than the stated one.</summary>
    OtherTenant,
}

/// <summary>Why a name is not bound, with the tenant that was stated and the one Entra names, where there is one.</summary>
public sealed record HomeTenantRefusal(HomeTenantRefusalReason Reason, string? StatedTenantId, string? EntraTenantId);

/// <summary>What a binding decision yields: the identity to bind, or the reason nothing is bound. Never both, never neither.</summary>
public sealed class BindingResolution
{
    private readonly GrantIdentity? _identity;
    private readonly HomeTenantRefusal? _refusal;

    private BindingResolution(GrantIdentity? identity, HomeTenantRefusal? refusal)
    {
        _identity = identity;
        _refusal = refusal;
    }

    public static BindingResolution Of(GrantIdentity identity) => new(identity, null);

    public static BindingResolution Refused(HomeTenantRefusal refusal) => new(null, refusal);

    /// <summary>True with the identity to bind; false with the reason nothing is bound.</summary>
    public bool Binds([NotNullWhen(true)] out GrantIdentity? identity, [NotNullWhen(false)] out HomeTenantRefusal? refusal)
    {
        identity = _identity;
        refusal = _refusal;
        return identity != null;
    }
}
