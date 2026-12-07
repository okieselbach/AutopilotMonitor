using System.Security.Claims;
using AutopilotMonitor.Functions.Extensions;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// <see cref="ClaimsPrincipalExtensions.IsExternalIdentity"/>: a caller that is not a member of the token's tenant
/// never claims it (no first-login seed, no first-user Tenant Admin, no activation promotion). Positive evidence
/// only — every case expecting a member pins a false positive that would silently strand a genuine first sign-in.
/// A validated token carries tid and idp only under their inbound-mapped names, so both forms are covered.
/// <para>
/// <see cref="ClaimsPrincipalExtensions.MayBeExternalIdentity"/> is the stricter reading for the first pin of an
/// identity binding: it also counts an idp that names neither the token's tenant nor a known external provider.
/// </para>
/// </summary>
public class ExternalIdentityTests
{
    private const string Tid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string OtherTenant = "bbbbbbbb-1111-2222-3333-444444444444";
    private const string MappedTenantId = "http://schemas.microsoft.com/identity/claims/tenantid";
    private const string MappedIdp = "http://schemas.microsoft.com/identity/claims/identityprovider";

    private static ClaimsPrincipal Principal(params Claim[] extra) => WithUpn("alice@contoso.example", extra);

    private static ClaimsPrincipal WithUpn(string upn, params Claim[] extra)
    {
        var claims = new List<Claim> { new(MappedTenantId, Tid), new(ClaimTypes.Upn, upn) };
        claims.AddRange(extra);
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    [Fact]
    public void Member_WithoutAnySignal_IsNotExternal()
        => Assert.False(Principal().IsExternalIdentity());

    // ── acct: Entra's guest flag ─────────────────────────────────────────────────

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void AcctClaim_GuestFlagDecides(string acct, bool external)
        => Assert.Equal(external, Principal(new Claim("acct", acct)).IsExternalIdentity());

    // ── #EXT#: the resource-tenant UPN of an external account ───────────────────

    [Theory]
    [InlineData("upn")]
    [InlineData(ClaimTypes.Upn)]
    [InlineData("preferred_username")]
    [InlineData("unique_name")]
    [InlineData(ClaimTypes.Name)]
    public void ExternalUpnMarker_InAnyUserNameClaim_IsExternal(string claimType)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(MappedTenantId, Tid),
            new Claim(claimType, "alice_contoso.example#ext#@fabrikam.example"),
        }, "TestAuth"));

        Assert.True(principal.IsExternalIdentity());
    }

    [Fact]
    public void ExternalUpnMarker_InTheDisplayName_IsNoEvidence()
        => Assert.False(Principal(new Claim("name", "Alice #EXT# Example")).IsExternalIdentity());

    [Fact]
    public void UnderscoreExtSuffix_IsNoEvidence_MemberNamingSchemesUseIt()
        => Assert.False(WithUpn("m.muster_ext_@contoso.example").IsExternalIdentity());

    // ── idp: where the account authenticated ────────────────────────────────────

    [Theory]
    [InlineData("https://sts.windows.net/" + OtherTenant + "/", true)]                // a guest of another Entra tenant
    [InlineData("https://login.microsoftonline.com/" + OtherTenant + "/v2.0", true)]
    [InlineData("https://sts.windows.net/9188040d-6c67-4c5b-b112-36a304b66dad/", true)] // the personal-account tenant
    [InlineData("live.com", true)]                                                    // a personal Microsoft account
    [InlineData("LIVE.COM", true)]
    [InlineData("mail", true)]                                                        // email one-time passcode
    [InlineData("google.com", true)]
    [InlineData("facebook.com", true)]
    [InlineData("https://sts.windows.net/" + Tid + "/", false)]                       // a member: its own tenant (v1 form, also under a v2 issuer)
    [InlineData("https://login.microsoftonline.com/" + Tid + "/v2.0", false)]
    [InlineData("http://adfs.contoso.example/adfs/services/trust", false)]            // an unknown host: no evidence either way
    [InlineData("https://auth.idp.example/" + OtherTenant + "/as", false)]            // a GUID segment on a foreign host: no evidence
    [InlineData("", false)]
    public void IdpClaim_NamesWhereTheAccountAuthenticated(string idp, bool external)
        => Assert.Equal(external, Principal(new Claim("idp", idp)).IsExternalIdentity());

    [Theory]
    [InlineData("idp")]
    [InlineData(MappedIdp)]
    public void IdpNamingAnotherTenant_IsExternal_InEitherClaimForm(string idpClaimType)
        => Assert.True(Principal(new Claim(idpClaimType, $"https://sts.windows.net/{OtherTenant}/")).IsExternalIdentity());

    [Theory]
    [InlineData("tid")]
    [InlineData(MappedTenantId)]
    public void IdpNamingTheOwnTenant_IsAMember_InEitherTenantClaimForm(string tenantClaimType)
    {
        // A validated token has no raw tid: comparing against it would call every member with an idp external.
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(tenantClaimType, Tid),
            new Claim(ClaimTypes.Upn, "alice@contoso.example"),
            new Claim(MappedIdp, $"https://sts.windows.net/{Tid}/"),
        }, "TestAuth"));

        Assert.False(principal.IsExternalIdentity());
    }

    // ── MayBeExternalIdentity: whom a token does not show to be a member ────────

    [Theory]
    [InlineData("http://adfs.contoso.example/adfs/services/trust")]   // a guest's federated SAML or WS-Fed provider
    [InlineData("https://auth.idp.example/" + OtherTenant + "/as")]   // a GUID segment on a foreign host
    [InlineData("https://auth.idp.example/" + Tid + "/as")]           // even the token's own tenant id there
    [InlineData("https://login.microsoftonline.com/common/v2.0")]     // an Entra sign-in host that names no tenant
    [InlineData("partner.example")]
    public void AnIdpNamingNeitherTheTokensTenantNorAKnownProvider_IsNoProofOfAGuest_AndNoneOfAMember(string idp)
    {
        var principal = Principal(new Claim("idp", idp));

        Assert.False(principal.IsExternalIdentity());
        Assert.True(principal.MayBeExternalIdentity());
    }

    [Theory]
    [InlineData("idp")]
    [InlineData(MappedIdp)]
    public void AnUnrecognizedIdp_CountsInEitherClaimForm(string idpClaimType)
        => Assert.True(Principal(new Claim(idpClaimType, "http://adfs.contoso.example/adfs/services/trust")).MayBeExternalIdentity());

    [Fact]
    public void AMembersToken_IsNeverTakenForExternal()
    {
        // Entra leaves idp out when it equals the issuer, and sends the issuer's own tenant otherwise.
        Assert.False(Principal().MayBeExternalIdentity());
        Assert.False(Principal(new Claim("idp", "")).MayBeExternalIdentity());
        Assert.False(Principal(new Claim("idp", $"https://sts.windows.net/{Tid}/")).MayBeExternalIdentity());
        Assert.False(Principal(new Claim(MappedIdp, $"https://login.microsoftonline.com/{Tid}/v2.0")).MayBeExternalIdentity());
        Assert.False(Principal(new Claim("acct", "0")).MayBeExternalIdentity());
        Assert.False(WithUpn("m.muster_ext_@contoso.example").MayBeExternalIdentity());
    }

    [Fact]
    public void EverySignalOfAnExternalIdentity_CountsHereToo()
    {
        Assert.True(Principal(new Claim("acct", "1")).MayBeExternalIdentity());
        Assert.True(WithUpn("alice_contoso.example#EXT#@fabrikam.example").MayBeExternalIdentity());
        Assert.True(Principal(new Claim("idp", $"https://sts.windows.net/{OtherTenant}/")).MayBeExternalIdentity());
        Assert.True(Principal(new Claim(MappedIdp, "live.com")).MayBeExternalIdentity());
        Assert.True(Principal(new Claim("idp", "mail")).MayBeExternalIdentity());
    }

    // ── ExternalIdentitySignal: what the log names ──────────────────────────────

    /// <summary>A token's claims (type, value pairs), and the signal the log names for it; null for a member's token.</summary>
    public static TheoryData<string[], string?> Signals => new()
    {
        { new string[0], null },
        { new[] { "acct", "0" }, null },
        { new[] { "idp", $"https://sts.windows.net/{Tid}/" }, null },
        { new[] { MappedIdp, $"https://login.microsoftonline.com/{Tid}/v2.0" }, null },
        { new[] { "idp", "" }, null },
        { new[] { "acct", "1" }, "acct=1" },
        { new[] { "upn", "alice_contoso.example#EXT#@fabrikam.example" }, "#EXT#" },
        { new[] { "idp", $"https://sts.windows.net/{OtherTenant}/" }, $"idp=https://sts.windows.net/{OtherTenant}/" },
        { new[] { MappedIdp, "live.com" }, "idp=live.com" },
        { new[] { "idp", " http://adfs.contoso.example/adfs/services/trust " }, "idp=http://adfs.contoso.example/adfs/services/trust" },
        { new[] { "acct", "1", "idp", $"https://sts.windows.net/{OtherTenant}/" }, "acct=1" },
    };

    [Theory]
    [MemberData(nameof(Signals))]
    public void TheSignal_NamesWhatInTheTokenLeavesOpenThatItsCallerIsExternal(string[] claims, string? expected)
    {
        // The log of a refused first pin shows which sign decided, so a member whose token names, say, its domain's
        // federation server is told apart from a guest without decoding a token.
        var principal = Principal(Enumerable.Range(0, claims.Length / 2).Select(i => new Claim(claims[2 * i], claims[2 * i + 1])).ToArray());

        Assert.Equal(expected, principal.ExternalIdentitySignal());
        Assert.Equal(expected != null, principal.MayBeExternalIdentity());
    }
}
