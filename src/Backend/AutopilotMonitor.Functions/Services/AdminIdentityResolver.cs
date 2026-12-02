using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// Resolves the Entra identity (home tenant id + object id) behind a UPN at grant time WITHOUT operator
/// input, so granting a cross-tenant role is "type the UPN" and the identity binding is self-maintaining:
/// <list type="number">
/// <item><b>Sign-in history</b> (<see cref="Constants.TableNames.UserActivity"/>): the person has signed in
/// before ⇒ tid + oid are known and verified (both came from validated tokens). Ambiguous history (the same
/// UPN string seen under more than one tenant) is NOT auto-resolved — that is the very situation the binding
/// exists for, and only the operator can say which one is meant.</item>
/// <item><b>UPN domain → onboarded tenant</b>: the person has never signed in, but their UPN domain is the
/// domain of an onboarded tenant ⇒ tid is known; the oid is pinned on their first sign-in from that tenant.</item>
/// </list>
/// Neither ⇒ null; the caller asks the operator to pick the home tenant (the only manual step left, and only
/// for a UPN whose domain the platform has never seen).
/// </summary>
public class AdminIdentityResolver
{
    private readonly IMetricsRepository _metricsRepo;
    private readonly TenantConfigurationService _tenantConfigService;
    private readonly ILogger<AdminIdentityResolver> _logger;

    public AdminIdentityResolver(
        IMetricsRepository metricsRepo,
        TenantConfigurationService tenantConfigService,
        ILogger<AdminIdentityResolver> logger)
    {
        _metricsRepo = metricsRepo;
        _tenantConfigService = tenantConfigService;
        _logger = logger;
    }

    public virtual async Task<ResolvedAdminIdentity?> ResolveAsync(string upn)
    {
        upn = upn.ToLowerInvariant();

        var signIns = await _metricsRepo.GetSignInIdentitiesByUpnAsync(upn);
        var tenants = signIns.Select(s => s.TenantId.ToLowerInvariant()).Distinct().ToList();
        if (tenants.Count == 1)
        {
            // Most recent sign-in wins for the oid (a re-created account in the same tenant shows up as a
            // newer oid; the older one would be refused at sign-in anyway).
            var latest = signIns.OrderByDescending(s => s.LastLoginAt).First();
            return new ResolvedAdminIdentity(tenants[0],
                string.IsNullOrWhiteSpace(latest.ObjectId) ? null : latest.ObjectId.ToLowerInvariant(),
                ResolvedAdminIdentity.SourceSignIn, latest.LastLoginAt);
        }
        if (tenants.Count > 1)
        {
            _logger.LogWarning("[IdentityBinding] {Upn} has sign-ins from {Count} different tenants — not auto-resolving the home tenant",
                upn, tenants.Count);
            return null;
        }

        var at = upn.LastIndexOf('@');
        if (at <= 0 || at == upn.Length - 1)
            return null;
        var domain = upn[(at + 1)..];

        var configs = await _tenantConfigService.GetAllConfigurationsAsync();
        var byDomain = configs
            .Where(c => !string.IsNullOrWhiteSpace(c.DomainName)
                        && string.Equals(c.DomainName.Trim(), domain, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.TenantId.ToLowerInvariant())
            .Distinct()
            .ToList();
        if (byDomain.Count == 1)
            return new ResolvedAdminIdentity(byDomain[0], null, ResolvedAdminIdentity.SourceDomain);

        return null;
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
}

/// <summary>
/// Outcome of <see cref="AdminIdentityResolver.ResolveAsync"/>: the home tenant, the object id and time of the newest
/// sign-in when the person has signed in before (null ⇒ pinned on first sign-in), and where the answer came from.
/// </summary>
public sealed record ResolvedAdminIdentity(string TenantId, string? ObjectId, string Source, DateTime? SignedInAt = null)
{
    public const string SourceSignIn = "sign-in";
    public const string SourceDomain = "domain";

    /// <summary>The newest sign-in under the UPN as a hint for the grant; null when nobody signed in with it.</summary>
    public SignInHint? SignIn => ObjectId != null && SignedInAt.HasValue ? new SignInHint(ObjectId, SignedInAt.Value) : null;
}

/// <summary>
/// The newest sign-in under a UPN (D-458): which account, and when. A grant checks an existing pinned binding against
/// it, and it never pins: it may name a previous holder of the name.
/// </summary>
public sealed record SignInHint(string ObjectId, DateTime At);
