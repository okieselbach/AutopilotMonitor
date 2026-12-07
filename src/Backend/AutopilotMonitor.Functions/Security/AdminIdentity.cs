using System.Security.Claims;
using AutopilotMonitor.Functions.Extensions;
using AutopilotMonitor.Functions.Helpers;

namespace AutopilotMonitor.Functions.Security;

/// <summary>
/// The complete caller identity that cross-tenant role resolution is keyed on: the mutable, display-grade
/// UPN (the key under which role rows are stored) PLUS the immutable Entra pair that must match the UPN's
/// <see cref="Shared.DataAccess.AdminIdentityBinding"/> — the validated JWT <c>tid</c> and <c>oid</c>.
/// <para>
/// The API deliberately accepts tokens from ANY Entra tenant, and <c>upn</c>/<c>preferred_username</c> can be
/// re-created in a foreign tenant (domain re-registration) or re-assigned inside the home tenant (UPN recycling).
/// A UPN string alone therefore never resolves a GlobalAdmin/GlobalReader or delegated (MSP) role; only this
/// triple does. Construction is total: a principal lacking any of the three claims yields <c>null</c>, which
/// every consumer treats as "no cross-tenant role" (fail-closed).
/// </para>
/// </summary>
/// <param name="Upn">The principal key (lowercase) — the row key of the role tables: a person's UPN, or
/// <c>app:&lt;client-id&gt;</c> for an application principal (<see cref="Shared.Constants.PrincipalKeys"/>).</param>
/// <param name="TenantId">The JWT <c>tid</c> (lowercase) — the caller's home tenant.</param>
/// <param name="ObjectId">The JWT <c>oid</c> (lowercase) — the caller's object id in that tenant (for an
/// application the service principal's object id, which differs per tenant).</param>
/// <param name="ClientCapped">True for a person whose token a foreign client application obtained and the
/// client-app binding admitted (<see cref="ClientAppBinding"/>).</param>
public sealed record AdminIdentity(string Upn, string TenantId, string ObjectId, bool ClientCapped = false)
{
    /// <summary>
    /// True when the key names an application (app-only token). Applications are capped everywhere: never
    /// a platform role, never more than Viewer in a tenant, never more than DelegatedReader on a managed
    /// tenant — the caps live in the respective role services, <see cref="IsCapped"/> is what they switch on.
    /// </summary>
    public bool IsApplication => Shared.Constants.PrincipalKeys.IsApplication(Upn);

    /// <summary>The application caps apply: an application principal, or a person reached through a foreign client.</summary>
    public bool IsCapped => IsApplication || ClientCapped;

    /// <summary>
    /// What the caller's token says about itself. Null for an identity rebuilt from stored data instead of a token:
    /// an unpinned identity binding is pinned only by a token (D-462), so such an identity never pins one and gets no
    /// role from it.
    /// </summary>
    public TokenFacts? Token { get; init; }

    /// <summary>When Entra issued the caller's token (the JWT <c>iat</c>, UTC); null without a token or without the claim.</summary>
    public DateTime? IssuedAtUtc => Token?.IssuedAtUtc;

    /// <summary>
    /// The caller's token does not show a member of the token's tenant
    /// (<see cref="ClaimsPrincipalExtensions.MayBeExternalIdentity"/>). Such a caller never takes the first pin of an
    /// identity binding; it gets a role only from a binding an operator pinned to its object id.
    /// </summary>
    public bool MayBeExternal => Token is { MayBeExternal: true };

    /// <summary>Builds the identity from a validated principal, or null when upn, tid or oid is missing.</summary>
    public static AdminIdentity? FromPrincipal(ClaimsPrincipal? principal)
        => principal == null
            ? null
            : WithToken(Create(principal.GetUserPrincipalName(), principal.GetTenantId(), principal.GetObjectId(),
                principal.IsClientCapped()), TokenFacts.Of(principal));

    /// <summary>Builds the identity from the middleware-resolved request context, or null when incomplete.</summary>
    public static AdminIdentity? FromRequestContext(RequestContext context)
        => WithToken(Create(context.UserPrincipalName, context.TenantId, context.ObjectId, context.ClientCapped), context.Token);

    private static AdminIdentity? WithToken(AdminIdentity? identity, TokenFacts? token)
        => identity == null ? null : identity with { Token = token };

    /// <summary>
    /// Normalizing factory: all three parts required (whitespace counts as missing), all lowercased. Without a token
    /// behind it the identity carries no <see cref="Token"/>: it never pins an identity binding.
    /// </summary>
    public static AdminIdentity? Create(string? upn, string? tenantId, string? objectId, bool clientCapped = false)
    {
        if (string.IsNullOrWhiteSpace(upn) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId))
            return null;
        return new AdminIdentity(upn.ToLowerInvariant(), tenantId.ToLowerInvariant(), objectId.ToLowerInvariant(), clientCapped);
    }
}

/// <summary>
/// The two facts of a token that decide whether its caller may take the first pin of an identity binding: when Entra
/// issued it (the JWT <c>iat</c>, UTC; null without the claim), and what in it leaves open that the caller is external
/// to the token's tenant (<see cref="ClaimsPrincipalExtensions.ExternalIdentitySignal"/>; null for a member's token).
/// They exist only together: whoever states an issue time states the other fact with it, so "external" never becomes
/// false by being left out.
/// </summary>
public sealed record TokenFacts(DateTime? IssuedAtUtc, string? ExternalSignal)
{
    /// <summary>The token leaves open that its caller is external to the token's tenant (<see cref="ClaimsPrincipalExtensions.MayBeExternalIdentity"/>).</summary>
    public bool MayBeExternal => ExternalSignal != null;

    /// <summary>The facts of a validated principal's token.</summary>
    public static TokenFacts Of(ClaimsPrincipal principal) => new(principal.GetIssuedAtUtc(), principal.ExternalIdentitySignal());
}
