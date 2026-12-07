using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using Microsoft.Azure.Functions.Worker;

namespace AutopilotMonitor.Functions.Extensions;

/// <summary>
/// Extension methods for extracting user information from JWT token claims
/// </summary>
public static class ClaimsPrincipalExtensions
{
    /// <summary>
    /// Extracts the ClaimsPrincipal from the FunctionContext
    /// </summary>
    public static ClaimsPrincipal? GetUser(this FunctionContext context)
    {
        // Azure Functions Isolated Worker: Try FunctionContext.Items first
        // This is set by AuthenticationMiddleware and is more reliable than httpContext.User
        if (context.Items.TryGetValue("ClaimsPrincipal", out var principalObj)
            && principalObj is ClaimsPrincipal principal)
        {
            return principal;
        }

        // Fallback to HTTP context (may not work reliably in isolated worker)
        var httpContext = context.GetHttpContext();
        return httpContext?.User;
    }

    /// <summary>
    /// Gets the tenant ID (tid) from the token claims
    /// This is the tenant ID of the user's Azure AD tenant, not your tenant!
    /// Supports both v1.0 and v2.0 token formats
    /// </summary>
    public static string? GetTenantId(this ClaimsPrincipal principal)
    {
        return principal.FindFirst("tid")?.Value
               ?? principal.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value;
    }

    /// <summary>
    /// The caller's principal key — the value every role table is keyed on (see
    /// <see cref="AutopilotMonitor.Shared.Constants.PrincipalKeys"/>). For a person it is the UPN
    /// (<c>upn</c>, falling back to <c>preferred_username</c>; v1.0 and v2.0 shapes); for an application
    /// principal (an app-only token, see <see cref="IsApplicationPrincipal"/>) it is
    /// <c>app:&lt;client-id&gt;</c>, so a service flows through membership, whitelist, delegation, audit and
    /// throttling exactly like a person without any consumer having to know the difference.
    /// <para>
    /// Display / audit / row-key use only. The UPN claims are mutable and reusable across tenants, so no
    /// cross-tenant authorization is keyed on this value alone — role resolution takes the full
    /// <see cref="Security.AdminIdentity"/> (key + tid + oid) and verifies it against the identity binding.
    /// </para>
    /// </summary>
    public static string? GetUserPrincipalName(this ClaimsPrincipal principal)
    {
        var upn = principal.FindFirst("upn")?.Value
               ?? principal.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn")?.Value
               ?? principal.FindFirst("preferred_username")?.Value;
        if (upn != null)
            return upn;

        var applicationId = principal.IsApplicationPrincipal() ? principal.GetApplicationId() : null;
        return applicationId == null ? null : AutopilotMonitor.Shared.Constants.PrincipalKeys.ForApplication(applicationId);
    }

    /// <summary>
    /// True for an app-only token (client-credentials, e.g. a workload with a federated credential): Entra
    /// stamps <c>idtyp = app</c> on access tokens for this API (optional claim on the app registration).
    /// A token without the claim is a user token by definition — the classification fails closed to
    /// "person", who then needs a UPN like everyone else.
    /// </summary>
    public static bool IsApplicationPrincipal(this ClaimsPrincipal principal)
        => string.Equals(principal.FindFirst("idtyp")?.Value, "app", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a delegated token from a foreign client application that the client-app binding admitted
    /// (<see cref="Security.ClientAppBinding"/>): the person keeps their identity, but is capped like an
    /// application principal.
    /// </summary>
    public static bool IsClientCapped(this ClaimsPrincipal principal)
        => Security.ClientAppBinding.IsCapped(principal);

    /// <summary>Application principal or admitted foreign client: the callers every application cap applies to.</summary>
    public static bool IsCappedPrincipal(this ClaimsPrincipal principal)
        => principal.IsApplicationPrincipal() || principal.IsClientCapped();

    private const string ExternalUpnMarker = "#EXT#";
    private const string IdentityProviderClaimType = "http://schemas.microsoft.com/identity/claims/identityprovider";

    // Raw and inbound-mapped names of the claims that carry a user name — never the display name ("name").
    private static readonly string[] UserNameClaimTypes =
        { "upn", ClaimTypes.Upn, "preferred_username", "unique_name", ClaimTypes.Name };

    // idp values that only an external account carries in a workforce tenant: a personal Microsoft account,
    // an email one-time passcode, the social sign-in providers.
    private static readonly HashSet<string> ExternalOnlyIdentityProviders =
        new(StringComparer.OrdinalIgnoreCase) { "live.com", "mail", "google.com", "facebook.com" };

    // The Entra token service: an idp URI on one of these hosts names the authenticating tenant first.
    private static readonly HashSet<string> EntraSignInHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        new Uri(AutopilotMonitor.Shared.Constants.EntraLoginBaseUrl).Host, "sts.windows.net", "login.windows.net", "login.microsoft.com",
    };

    private static readonly Guid PersonalMicrosoftAccountTenantId = new("9188040d-6c67-4c5b-b112-36a304b66dad");

    /// <summary>
    /// True when the token shows that the caller is not a member of the token's tenant (<c>tid</c>): a B2B guest
    /// or another external identity. Such a caller keeps what the tenant grants it explicitly but never claims the
    /// tenant — no first-login seed, no first-user Tenant Admin, no activation promotion, no write in the roleless
    /// signup window. Positive evidence only; a token without any of these signals is a member's:
    /// <list type="bullet">
    /// <item><c>acct = 1</c>, Entra's guest flag (an optional claim of the API app registration);</item>
    /// <item><c>#EXT#</c> in a user-name claim, the resource-tenant UPN Entra gives external accounts;</item>
    /// <item>an <c>idp</c> naming a personal Microsoft account, an external sign-in provider, or another tenant on
    /// an Entra sign-in host. A member's token carries no <c>idp</c> or one naming its own tenant. An <c>idp</c> on
    /// any other host is no evidence: a false positive would silently strand a genuine first sign-in.</item>
    /// </list>
    /// Inbound claim mapping renames <c>tid</c> and <c>idp</c>, so both are read in either form.
    /// </summary>
    public static bool IsExternalIdentity(this ClaimsPrincipal principal)
        => principal.GuestSignal() != null || principal.AuthenticatedBy() == IdentityProviderKind.Elsewhere;

    /// <summary>
    /// True when the token does not show its caller to be a member of the token's tenant: every signal of
    /// <see cref="IsExternalIdentity"/>, and any <c>idp</c> that names something else than that tenant. Entra sends an
    /// <c>idp</c> that differs from the issuer only for an account outside the issuer's tenant, and a guest who signs in
    /// through a federated SAML or WS-Fed provider carries that provider's issuer there, on a host of its own.
    /// <see cref="IsExternalIdentity"/> lets such a value pass because a false positive there strands a tenant's first
    /// sign-in. This one decides who takes the first pin of an identity binding: a false "member" hands a cross-tenant
    /// role to the wrong account, a false "external" asks an operator for the account's object id.
    /// </summary>
    public static bool MayBeExternalIdentity(this ClaimsPrincipal principal)
        => principal.ExternalIdentitySignal() != null;

    /// <summary>
    /// What makes <see cref="MayBeExternalIdentity"/> true, for the log: <c>acct=1</c>, <c>#EXT#</c>, or <c>idp=</c>
    /// followed by the claim's value; null for a token that shows a member of its tenant. An <c>idp</c> value is the
    /// issuer URI of a sign-in service or the name of a provider, never a person's name, so a false "external" shows in
    /// the log as what it is: a member whose token named, say, its domain's federation server.
    /// </summary>
    public static string? ExternalIdentitySignal(this ClaimsPrincipal principal)
        => principal.GuestSignal()
           ?? (principal.AuthenticatedBy() is IdentityProviderKind.NotNamed or IdentityProviderKind.TokenTenant
               ? null
               : "idp=" + principal.IdentityProvider());

    /// <summary>The guest flag (<c>acct=1</c>) or the <c>#EXT#</c> marker in a user-name claim; null without either.</summary>
    private static string? GuestSignal(this ClaimsPrincipal principal)
        => string.Equals(principal.FindFirst("acct")?.Value?.Trim(), "1", StringComparison.Ordinal) ? "acct=1"
           : UserNameClaimTypes.Any(type => IsExternalUpn(principal.FindFirst(type)?.Value)) ? ExternalUpnMarker
           : null;

    /// <summary>The <c>idp</c> claim in either form, trimmed; null without one.</summary>
    private static string? IdentityProvider(this ClaimsPrincipal principal)
        => (principal.FindFirst("idp")?.Value ?? principal.FindFirst(IdentityProviderClaimType)?.Value)?.Trim();

    /// <summary>True when a user name carries the <c>#EXT#</c> marker of an external account's resource-tenant UPN.</summary>
    internal static bool IsExternalUpn(string? userName)
        => userName != null && userName.Contains(ExternalUpnMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>What a token's <c>idp</c> claim says about where its account authenticated, read against the token's tenant.</summary>
    private enum IdentityProviderKind
    {
        /// <summary>A value that names neither a known external provider nor a tenant on an Entra sign-in host.</summary>
        Unrecognized = 0,

        /// <summary>No <c>idp</c>: Entra leaves it out when it equals the issuer.</summary>
        NotNamed,

        /// <summary>The token's own tenant on an Entra sign-in host.</summary>
        TokenTenant,

        /// <summary>A personal Microsoft account, an external sign-in provider, or another tenant on an Entra sign-in host.</summary>
        Elsewhere,
    }

    private static IdentityProviderKind AuthenticatedBy(this ClaimsPrincipal principal)
    {
        var idp = principal.IdentityProvider();
        if (string.IsNullOrEmpty(idp))
            return IdentityProviderKind.NotNamed;
        if (ExternalOnlyIdentityProviders.Contains(idp))
            return IdentityProviderKind.Elsewhere;
        if (!Uri.TryCreate(idp, UriKind.Absolute, out var uri) || !EntraSignInHosts.Contains(uri.Host))
            return IdentityProviderKind.Unrecognized;
        if (!Guid.TryParse(uri.AbsolutePath.Trim('/').Split('/')[0], out var authenticatingTenant))
            return IdentityProviderKind.Unrecognized;
        return authenticatingTenant != PersonalMicrosoftAccountTenantId
               && Guid.TryParse(principal.GetTenantId(), out var tokenTenant)
               && authenticatingTenant == tokenTenant
            ? IdentityProviderKind.TokenTenant
            : IdentityProviderKind.Elsewhere;
    }

    /// <summary>
    /// The caller's rate-limit budget class (<see cref="Security.ThrottleSurface"/>), from signed claims
    /// only: <c>appidacr</c> (v1.0) / <c>azpacr</c> (v2.0) say how the CLIENT authenticated — <c>0</c> is a
    /// public client (the portal SPA, PKCE), <c>1</c> a client secret, <c>2</c> a certificate (the MCP
    /// server and server-side integrations). An app-only token, any other value and a missing claim
    /// fail closed to <see cref="Security.ThrottleSurface.Integration"/>, the stricter budget.
    /// </summary>
    public static Security.ThrottleSurface GetThrottleSurface(this ClaimsPrincipal principal)
    {
        if (principal.IsApplicationPrincipal())
            return Security.ThrottleSurface.Integration;

        var acr = principal.FindFirst("appidacr")?.Value ?? principal.FindFirst("azpacr")?.Value;
        return string.Equals(acr?.Trim(), "0", StringComparison.Ordinal)
            ? Security.ThrottleSurface.Portal
            : Security.ThrottleSurface.Integration;
    }

    /// <summary>
    /// The calling application's Entra application (client) id: <c>appid</c> on v1.0 tokens, <c>azp</c> on
    /// v2.0 tokens. Null when the token names no client (never the case for a token Entra issued).
    /// </summary>
    public static string? GetApplicationId(this ClaimsPrincipal principal)
    {
        var id = principal.FindFirst("appid")?.Value ?? principal.FindFirst("azp")?.Value;
        return string.IsNullOrWhiteSpace(id) ? null : id.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Stable per-caller identity for THROTTLING keys — never for authorization or audit.
    /// <para>
    /// Prefers the object id (<c>oid</c>): it is unique per Entra account, so two accounts in different
    /// tenants that happen to share a UPN string (the API accepts tokens from any tenant) get separate
    /// buckets instead of throttling each other. Falls back to the UPN, then to the remaining token
    /// subject claims (<c>sub</c> → <c>appid</c>/<c>azp</c>) because a valid token need not carry
    /// a user identity at all: AuthenticationMiddleware validates issuer/audience/lifetime/signature
    /// but requires no <c>upn</c>, so an app-only (client-credentials) token authenticates fine and
    /// reaches every AuthenticatedUser route. Without this fallback such a caller would present an
    /// empty identity and skip per-user rate limiting entirely.
    /// </para>
    /// <para>
    /// Both the raw and the WS-Fed-mapped claim names are checked: JwtSecurityTokenHandler runs with
    /// inbound claim mapping ON, so <c>oid</c>/<c>sub</c> may arrive under their schema URIs.
    /// </para>
    /// Returns null only for a principal carrying no identifying claim whatsoever; callers must
    /// decide fail-closed what that means (see <c>RequestContext.CallerId</c>).
    /// </summary>
    public static string? GetCallerId(this ClaimsPrincipal principal)
    {
        return principal.GetObjectId()
               ?? principal.GetUserPrincipalName()
               ?? principal.FindFirst("sub")?.Value
               ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
               ?? principal.FindFirst("appid")?.Value
               ?? principal.FindFirst("azp")?.Value;
    }

    /// <summary>
    /// Gets the user's display name from token claims
    /// Supports both v1.0 and v2.0 token formats
    /// </summary>
    public static string? GetDisplayName(this ClaimsPrincipal principal)
    {
        return principal.FindFirst("name")?.Value
               ?? principal.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name")?.Value;
    }

    /// <summary>
    /// Gets the user's email address from token claims
    /// Supports both v1.0 and v2.0 token formats
    /// </summary>
    public static string? GetEmail(this ClaimsPrincipal principal)
    {
        return principal.FindFirst("email")?.Value
               ?? principal.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")?.Value;
    }

    /// <summary>
    /// Gets the user's object ID (oid) from token claims
    /// This is the unique identifier for the user in their Azure AD tenant
    /// Supports both v1.0 and v2.0 token formats
    /// </summary>
    public static string? GetObjectId(this ClaimsPrincipal principal)
    {
        return principal.FindFirst("oid")?.Value
               ?? principal.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;
    }

    // Largest Unix second DateTimeOffset can represent (9999-12-31T23:59:59Z).
    private const long MaxUnixSeconds = 253_402_300_799;

    /// <summary>
    /// When Entra issued the token: the <c>iat</c> claim, whole seconds since the Unix epoch, as UTC. Inbound claim
    /// mapping leaves <c>iat</c> under its raw name (pinned by a test against a validated token). Null when the
    /// claim is missing or not a positive whole number; a caller that gates on the issue time treats null as "too
    /// old" and fails closed.
    /// </summary>
    public static DateTime? GetIssuedAtUtc(this ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst("iat")?.Value;
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
               && seconds > 0 && seconds <= MaxUnixSeconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;
    }

    /// <summary>
    /// Gets the application (client) ID that the token was issued for
    /// </summary>
    public static string? GetAudience(this ClaimsPrincipal principal)
    {
        return principal.FindFirst("aud")?.Value;
    }

    /// <summary>
    /// Gets the issuer of the token
    /// </summary>
    public static string? GetIssuer(this ClaimsPrincipal principal)
    {
        return principal.FindFirst("iss")?.Value;
    }

    /// <summary>
    /// Checks if the principal has a valid tenant ID claim
    /// </summary>
    public static bool HasTenantId(this ClaimsPrincipal principal)
    {
        var tenantId = principal.GetTenantId();
        return !string.IsNullOrEmpty(tenantId);
    }

    /// <summary>
    /// Gets all Entra ID app-role values assigned to the user (the "roles" claim emitted by the
    /// application's Enterprise App). Returns an empty list when no app roles are present.
    /// Reads both the raw "roles"/"role" claims and the mapped <see cref="ClaimTypes.Role"/> URI
    /// to stay robust regardless of JwtSecurityTokenHandler inbound claim mapping. App roles are
    /// multi-valued; duplicates are removed case-insensitively.
    /// </summary>
    public static IReadOnlyList<string> GetAppRoles(this ClaimsPrincipal principal)
    {
        return principal.Claims
            .Where(c => c.Type == "roles" || c.Type == "role" || c.Type == ClaimTypes.Role)
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Gets all claims as a dictionary for debugging purposes
    /// </summary>
    public static Dictionary<string, string> GetAllClaims(this ClaimsPrincipal principal)
    {
        return principal.Claims
            .GroupBy(c => c.Type)
            .ToDictionary(
                g => g.Key,
                g => string.Join(", ", g.Select(c => c.Value))
            );
    }
}
