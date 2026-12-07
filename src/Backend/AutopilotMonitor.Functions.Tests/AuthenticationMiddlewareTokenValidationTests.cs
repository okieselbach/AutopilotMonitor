using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using AutopilotMonitor.Functions.Extensions;
using AutopilotMonitor.Functions.Middleware;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Exercises the security-critical JWT-validation seam of <see cref="AuthenticationMiddleware"/> —
/// <see cref="AuthenticationMiddleware.BuildTokenValidationParameters"/> — end to end against
/// locally-minted tokens and a test signing key. This pins the rejects the middleware relies on that
/// were previously untestable (they lived inline behind a live OIDC ConfigurationManager + HttpContext):
/// the RS256/PS256 whitelist that hard-blocks <c>alg:none</c> and the HS family (algorithm-confusion
/// defence), lifetime, audience and issuer validation, plus real signature verification.
///
/// The complementary pre-signature gates <see cref="AuthenticationMiddleware.IsValidTenantId"/> and
/// <see cref="AuthenticationMiddleware.BuildTenantAuthority"/> are pinned below too.
/// </summary>
public class AuthenticationMiddlewareTokenValidationTests
{
    private const string ClientId = "11112222-3333-4444-5555-666677778888";
    private const string Tid      = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private static string V2Issuer => $"https://login.microsoftonline.com/{Tid}/v2.0";

    // A stable RSA key used both to sign tokens and (its public half) as the TVP signing key.
    private static readonly RsaSecurityKey RsaKey = new(RSA.Create(2048)) { KeyId = "test-rsa" };
    private static SigningCredentials RsaCreds => new(RsaKey, SecurityAlgorithms.RsaSha256);

    private static string Mint(
        SigningCredentials? creds,
        string issuer = null!,
        string audience = ClientId,
        string tid = Tid,
        DateTime? notBefore = null,
        DateTime? expires = null,
        IEnumerable<Claim>? extraClaims = null)
    {
        var token = new JwtSecurityToken(
            issuer: issuer ?? V2Issuer,
            audience: audience,
            claims: new[] { new Claim("tid", tid) }.Concat(extraClaims ?? Array.Empty<Claim>()),
            notBefore: notBefore ?? DateTime.UtcNow.AddMinutes(-5),
            expires: expires ?? DateTime.UtcNow.AddMinutes(30),
            signingCredentials: creds); // null creds → alg "none", unsigned
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static ClaimsPrincipal Validate(string jwt, SecurityKey? tvpKey = null)
    {
        var tvp = AuthenticationMiddleware.BuildTokenValidationParameters(
            new[] { tvpKey ?? RsaKey }, ClientId);
        return new JwtSecurityTokenHandler().ValidateToken(jwt, tvp, out _);
    }

    // ── Happy path ───────────────────────────────────────────────────────

    [Fact]
    public void ValidRs256Token_validates_and_exposes_tid()
    {
        var principal = Validate(Mint(RsaCreds));

        Assert.NotNull(principal);
        Assert.True(principal.Identity?.IsAuthenticated);
        // JwtSecurityTokenHandler remaps "tid" to the tenantid schema URI, so match by value.
        Assert.Contains(principal.Claims, c => c.Value == Tid);
    }

    [Fact]
    public void ApiPrefixedAudience_is_accepted()
    {
        // The middleware accepts both {clientId} and api://{clientId}.
        var principal = Validate(Mint(RsaCreds, audience: $"api://{ClientId}"));

        Assert.NotNull(principal);
    }

    [Fact]
    public void V1IssuerToken_is_accepted()
    {
        var principal = Validate(Mint(RsaCreds, issuer: $"https://sts.windows.net/{Tid}/"));

        Assert.NotNull(principal);
    }

    // ── Algorithm-confusion defence ──────────────────────────────────────

    [Fact]
    public void UnsignedNoneAlgToken_is_rejected()
    {
        // alg:none / unsigned — RequireSignedTokens + the RS256/PS256 whitelist must reject it.
        Assert.ThrowsAny<SecurityTokenException>(() => Validate(Mint(creds: null)));
    }

    [Fact]
    public void Hs256Token_is_rejected()
    {
        // HS-family (symmetric) is outside the whitelist — the classic RS256→HS256 confusion attack.
        var hmac = new SigningCredentials(
            new SymmetricSecurityKey(new byte[32]), SecurityAlgorithms.HmacSha256);

        Assert.ThrowsAny<SecurityTokenException>(() => Validate(Mint(hmac)));
    }

    // ── Lifetime / audience / issuer / signature ─────────────────────────

    [Fact]
    public void ExpiredToken_is_rejected()
    {
        // Past the default 5-minute clock skew.
        Assert.Throws<SecurityTokenExpiredException>(() => Validate(
            Mint(RsaCreds, notBefore: DateTime.UtcNow.AddMinutes(-20), expires: DateTime.UtcNow.AddMinutes(-10))));
    }

    [Fact]
    public void WrongAudienceToken_is_rejected()
    {
        Assert.Throws<SecurityTokenInvalidAudienceException>(() => Validate(
            Mint(RsaCreds, audience: "api://some-other-app")));
    }

    [Fact]
    public void ForeignIssuerToken_is_rejected()
    {
        Assert.Throws<SecurityTokenInvalidIssuerException>(() => Validate(
            Mint(RsaCreds, issuer: "https://evil.example/")));
    }

    [Fact]
    public void TokenSignedByUnknownKey_is_rejected()
    {
        // Signed by a DIFFERENT RSA key than the one the TVP trusts → signature verification fails.
        var otherKey = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "attacker" };
        var forged = Mint(new SigningCredentials(otherKey, SecurityAlgorithms.RsaSha256));

        Assert.ThrowsAny<SecurityTokenException>(() => Validate(forged));
    }

    // ── External identity: the guest signals survive inbound claim mapping ──
    // A validated token carries tid and idp only under their mapped names, so a classifier reading the raw
    // names would call every member with an idp external, or every guest a member.

    [Theory]
    [InlineData("https://sts.windows.net/bbbbbbbb-1111-2222-3333-444444444444/", true)] // a guest of another Entra tenant
    [InlineData("live.com", true)]                                                     // a personal Microsoft account
    [InlineData("https://sts.windows.net/" + Tid + "/", false)]                        // a member: own tenant, v1 form under the v2 issuer
    public void IdpClaim_after_validation_decides_external_identity(string idp, bool external)
    {
        var principal = Validate(Mint(RsaCreds, extraClaims: new[] { new Claim("idp", idp) }));

        Assert.Equal(external, principal.IsExternalIdentity());
        Assert.Equal(external, principal.MayBeExternalIdentity());
    }

    [Fact]
    public void IdpClaim_of_a_federated_provider_after_validation_leaves_open_who_the_caller_is()
    {
        // A guest who signs in through a federated SAML or WS-Fed provider: no proof of a guest for the tenant's first
        // sign-in, no proof of a member for the first pin of an identity binding.
        var principal = Validate(Mint(RsaCreds, extraClaims: new[] { new Claim("idp", "http://adfs.partner.example/adfs/services/trust") }));

        Assert.False(principal.IsExternalIdentity());
        Assert.True(principal.MayBeExternalIdentity());
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void AcctClaim_after_validation_is_read_as_the_number_Entra_sends(string acct, bool external)
    {
        var principal = Validate(Mint(RsaCreds, extraClaims: new[] { new Claim("acct", acct, ClaimValueTypes.Integer32) }));

        Assert.Equal(external, principal.IsExternalIdentity());
    }

    [Fact]
    public void MemberToken_without_guest_signals_is_not_external()
    {
        var principal = Validate(Mint(RsaCreds, extraClaims: new[] { new Claim("upn", "alice@contoso.example") }));

        Assert.False(principal.IsExternalIdentity());
        // Validation adds no identity provider of its own: a member without an idp claim stays one for the first pin.
        Assert.False(principal.MayBeExternalIdentity());
    }

    // ── Issue time: the rename brake reads iat from the validated token ──
    // Entra sends iat as a JSON number; inbound claim mapping must leave it readable under its raw name.

    [Fact]
    public void IatClaim_after_validation_is_read_as_the_utc_issue_time()
    {
        var issuedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var iat = new Claim("iat", issuedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64);

        var principal = Validate(Mint(RsaCreds, extraClaims: new[] { iat }));

        var read = principal.GetIssuedAtUtc();
        Assert.Equal(issuedAt.UtcDateTime, read);
        Assert.Equal(DateTimeKind.Utc, read!.Value.Kind);
    }

    [Fact]
    public void Token_without_iat_has_no_issue_time()
    {
        var principal = Validate(Mint(RsaCreds));

        Assert.Null(principal.GetIssuedAtUtc());
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1764583200.5")]
    [InlineData("+1764583200")]
    [InlineData("253402300800")] // one second past the last representable instant
    public void Unusable_iat_values_read_as_no_issue_time(string raw)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("iat", raw) }, "test"));

        Assert.Null(principal.GetIssuedAtUtc());
    }

    // ── IsValidTenantId: pre-signature tid GUID gate ─────────────────────

    [Theory]
    [InlineData("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("not-a-guid", false)]
    [InlineData(@"DESKTOP-ABC\defaultuser0", false)]
    public void IsValidTenantId_requires_a_guid(string? tid, bool expected)
    {
        Assert.Equal(expected, AuthenticationMiddleware.IsValidTenantId(tid));
    }

    // ── BuildTenantAuthority: v1 vs v2 authority selection ───────────────

    [Fact]
    public void BuildTenantAuthority_uses_bare_authority_for_v1_sts_issuer()
    {
        Assert.Equal(
            $"https://login.microsoftonline.com/{Tid}",
            AuthenticationMiddleware.BuildTenantAuthority($"https://sts.windows.net/{Tid}/", Tid));
    }

    [Fact]
    public void BuildTenantAuthority_uses_v2_authority_for_v2_issuer()
    {
        Assert.Equal(
            $"https://login.microsoftonline.com/{Tid}/v2.0",
            AuthenticationMiddleware.BuildTenantAuthority(V2Issuer, Tid));
    }

    // ── Multi-audience: trust a second/rotated app registration alongside the primary ────
    // Config seam (EntraId:AdditionalClientIds) for the tenant-move window. See the runbook.

    private const string SecondaryClientId = "99998888-7777-6666-5555-444433332222";

    private static ClaimsPrincipal ValidateWith(string jwt, params string?[] clientIds)
    {
        var tvp = AuthenticationMiddleware.BuildTokenValidationParameters(
            new SecurityKey[] { RsaKey }, clientIds);
        return new JwtSecurityTokenHandler().ValidateToken(jwt, tvp, out _);
    }

    [Fact]
    public void SecondaryConfiguredAudience_is_accepted_alongside_primary()
    {
        var principal = ValidateWith(
            Mint(RsaCreds, audience: $"api://{SecondaryClientId}"), ClientId, SecondaryClientId);

        Assert.NotNull(principal);
    }

    [Fact]
    public void PrimaryAudience_still_accepted_when_secondary_configured()
    {
        var principal = ValidateWith(Mint(RsaCreds, audience: ClientId), ClientId, SecondaryClientId);

        Assert.NotNull(principal);
    }

    [Fact]
    public void AudienceOutsideConfiguredSet_is_rejected_even_with_secondary()
    {
        Assert.Throws<SecurityTokenInvalidAudienceException>(() => ValidateWith(
            Mint(RsaCreds, audience: "api://some-third-app"), ClientId, SecondaryClientId));
    }

    // ── Dual app-reg window (C4A8 move): primary=new app, legacy=old app via LegacyClientId ──
    // The middleware folds EntraId:LegacyClientId into the additional-id set via
    // CombineAdditionalClientIdSources, so both apps' tokens validate in bare AND api:// form.

    private const string NewAppId = "886ab5e2-6144-442c-80cc-9b28e0667731";
    private const string OldAppId = "1a400946-62c1-4ab4-aa37-f730ac89704d";

    [Theory]
    [InlineData(NewAppId)]
    [InlineData("api://" + NewAppId)]
    [InlineData(OldAppId)]
    [InlineData("api://" + OldAppId)]
    public void DualAppWindow_accepts_both_apps_tokens_in_both_audience_forms(string audience)
    {
        var clientIds = AuthenticationMiddleware.ResolveConfiguredClientIds(
            NewAppId,
            AuthenticationMiddleware.CombineAdditionalClientIdSources(OldAppId, null),
            out _);

        Assert.NotNull(ValidateWith(Mint(RsaCreds, audience: audience), clientIds));
    }

    [Fact]
    public void CombineAdditionalClientIdSources_joins_and_skips_empty_sources()
    {
        Assert.Equal($"{OldAppId},{SecondaryClientId}",
            AuthenticationMiddleware.CombineAdditionalClientIdSources(OldAppId, SecondaryClientId));
        Assert.Equal(OldAppId,
            AuthenticationMiddleware.CombineAdditionalClientIdSources($"  {OldAppId} ", null, ""));
        Assert.Null(AuthenticationMiddleware.CombineAdditionalClientIdSources(null, "", "   "));
    }

    // ── BuildValidAudiences: id → {id, api://id}, deduped, empties dropped ────────────────

    [Fact]
    public void BuildValidAudiences_expands_each_id_to_bare_and_api_forms()
    {
        Assert.Equal(
            new[] { "aaa", "api://aaa", "bbb", "api://bbb" },
            AuthenticationMiddleware.BuildValidAudiences(new[] { "aaa", "bbb" }));
    }

    [Fact]
    public void BuildValidAudiences_trims_dedupes_case_insensitively_and_drops_empties()
    {
        Assert.Equal(
            new[] { "aaa", "api://aaa" },
            AuthenticationMiddleware.BuildValidAudiences(new[] { "aaa", " aaa ", "", "  ", null, "AAA" }));
    }

    [Fact]
    public void BuildValidAudiences_empty_or_null_input_is_empty_fail_closed()
    {
        Assert.Empty(AuthenticationMiddleware.BuildValidAudiences(null));
        Assert.Empty(AuthenticationMiddleware.BuildValidAudiences(new string?[] { null, "  " }));
    }

    // ── ResolveConfiguredClientIds: primary + optional AdditionalClientIds parsing ────────
    // Additional entries must be GUIDs (client IDs always are); the primary stays verbatim.

    private const string SecondId = "11111111-2222-3333-4444-555555555555";
    private const string ThirdId = "66666666-7777-8888-9999-aaaaaaaaaaaa";
    private const string FourthId = "bbbbbbbb-cccc-dddd-eeee-ffffffffffff";

    [Theory]
    [InlineData("primary", null, new[] { "primary" })]                                   // unset ⇒ today's behaviour
    [InlineData("primary", "", new[] { "primary" })]
    [InlineData("primary", "   ", new[] { "primary" })]
    [InlineData("primary", SecondId, new[] { "primary", SecondId })]
    [InlineData("primary", SecondId + "," + ThirdId, new[] { "primary", SecondId, ThirdId })]
    [InlineData("primary", SecondId + "; " + ThirdId + " ,  " + FourthId, new[] { "primary", SecondId, ThirdId, FourthId })]
    [InlineData(SecondId, SecondId + "," + ThirdId, new[] { SecondId, ThirdId })]        // dedupe vs primary
    public void ResolveConfiguredClientIds_parses_trims_and_dedupes(
        string primary, string? additional, string[] expected)
    {
        Assert.Equal(expected, AuthenticationMiddleware.ResolveConfiguredClientIds(primary, additional, out var rejected));
        Assert.Empty(rejected);
    }

    [Fact]
    public void ResolveConfiguredClientIds_dedupes_case_insensitively_primary_form_wins()
    {
        // Uppercase primary (verbatim) vs the same id lowercase in AdditionalClientIds:
        // one entry survives, in the primary's original casing.
        var primaryUpper = SecondId.ToUpperInvariant();

        Assert.Equal(
            new[] { primaryUpper, ThirdId },
            AuthenticationMiddleware.ResolveConfiguredClientIds(primaryUpper, $"{SecondId}, {ThirdId}", out var rejected));
        Assert.Empty(rejected);
    }

    [Fact]
    public void ResolveConfiguredClientIds_null_primary_falls_back_to_additional_only()
    {
        Assert.Equal(
            new[] { SecondId },
            AuthenticationMiddleware.ResolveConfiguredClientIds(null, SecondId, out var rejected));
        Assert.Empty(rejected);
    }

    [Fact]
    public void ResolveConfiguredClientIds_drops_and_reports_malformed_additional_entries()
    {
        // A typo'd/garbage entry could never match a token's aud claim — it is dropped
        // (fail-closed) and surfaced via the out param so the middleware can log it.
        var ids = AuthenticationMiddleware.ResolveConfiguredClientIds(
            "primary", $"not-a-guid,{SecondId};11111111-2222", out var rejected);

        Assert.Equal(new[] { "primary", SecondId }, ids);
        Assert.Equal(new[] { "not-a-guid", "11111111-2222" }, rejected);
    }

    [Fact]
    public void ResolveConfiguredClientIds_malformed_primary_is_kept_verbatim_not_rejected()
    {
        // The primary's handling is deliberately unchanged — validation covers ONLY the
        // AdditionalClientIds seam. A broken primary breaks every login loudly on its own.
        var ids = AuthenticationMiddleware.ResolveConfiguredClientIds("oops", SecondId, out var rejected);

        Assert.Equal(new[] { "oops", SecondId }, ids);
        Assert.Empty(rejected);
    }

    [Fact]
    public void ResolveConfiguredClientIds_normalizes_additional_entries_to_canonical_guid_form()
    {
        // Entra aud claims are lowercase dashed GUIDs and audience comparison is ordinal —
        // brace/uppercase variants an operator might paste must still match after resolve.
        var ids = AuthenticationMiddleware.ResolveConfiguredClientIds(
            "primary", $"{{{SecondId}}};{ThirdId.ToUpperInvariant()}", out var rejected);

        Assert.Equal(new[] { "primary", SecondId, ThirdId }, ids);
        Assert.Empty(rejected);
    }

    // ── TruncateForLog: rejected config entries are never logged in full ──────────────────

    [Theory]
    [InlineData("short", "short")]
    [InlineData("12345678", "12345678")]
    [InlineData("not-a-guid-but-long", "not-a-gu…(19 chars)")]
    public void TruncateForLog_caps_entry_at_eight_chars_plus_length(string entry, string expected)
    {
        Assert.Equal(expected, AuthenticationMiddleware.TruncateForLog(entry));
    }
}
