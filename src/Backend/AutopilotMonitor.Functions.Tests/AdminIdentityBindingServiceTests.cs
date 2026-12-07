using System.Globalization;
using System.Security.Claims;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Pins <see cref="AdminIdentityBindingService"/> — the one place that decides whether a caller IS the
/// identity a cross-tenant-role UPN was granted for. The API accepts tokens from any Entra tenant and
/// upn/preferred_username are mutable, so a UPN string alone must never resolve a platform or delegated
/// role: only the (upn, tid, oid) triple matching the stored binding does. Covers the verdict matrix
/// (no binding / tenant mismatch / first-sign-in pin / pinned mismatch / concurrent-pin loss), the cache
/// invalidation after a pin, and the grant-time conflict rules (a grant never silently re-homes a UPN).
/// </summary>
public class AdminIdentityBindingServiceTests
{
    private const string Upn = "admin@vendor.example";
    private const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    private const string ForeignTenant = "22222222-2222-2222-2222-222222222222";
    private const string Oid = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";
    private const string OtherOid = "bbbbbbbb-2222-2222-2222-bbbbbbbbbbbb";

    /// <summary>When the stored binding was last written (its Table Timestamp): every write of the stand-in stamps it.</summary>
    private static readonly DateTimeOffset Written = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The <c>iat</c> of a token fetched after <see cref="Written"/>.</summary>
    private static readonly DateTime FreshIat = Written.UtcDateTime.AddMinutes(10);

    private static (AdminIdentityBindingService Svc, Mock<IAdminRepository> Repo) Build(AdminIdentityBinding? stored,
        IReadOnlyList<string>? crossTenantRowTables = null, ILogger<AdminIdentityBindingService>? logger = null)
    {
        var repo = new Mock<IAdminRepository>();
        // The tables holding a cross-tenant row of the UPN: none unless a test says so.
        repo.Setup(r => r.GetCrossTenantRowTablesAsync(It.IsAny<string>())).ReturnsAsync(crossTenantRowTables ?? Array.Empty<string>());
        // Stateful stand-in for the row: reads return `stored`, a pin mutates it under the repo's contract
        // (only onto an unpinned row homed in the caller's tenant), upserts replace it.
        repo.Setup(r => r.GetIdentityBindingAsync(It.IsAny<string>())).ReturnsAsync(() => stored);
        repo.Setup(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string _, string tid, string oid) =>
            {
                if (stored != null && !stored.IsObjectIdPinned && stored.TenantId == tid)
                    stored.ObjectId = oid;
                return stored;
            });
        // A person's first sign-in pins only with a token issued after the row's last write (D-462).
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync((string _, string tid, string oid, DateTime issuedAt) =>
            {
                if (stored != null && !stored.IsObjectIdPinned && stored.TenantId == tid && TokenFreshness.IssuedAfter(issuedAt, stored.WrittenAt))
                    stored.ObjectId = oid;
                return stored;
            });
        repo.Setup(r => r.UpsertIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()))
            .ReturnsAsync((string upn, string tid, string? oid, string by) =>
            {
                stored = new AdminIdentityBinding { Upn = upn, TenantId = tid, ObjectId = oid ?? string.Empty, BoundBy = by, WrittenAt = Written };
                return true;
            });
        // The grant's stamp after its row (D-458): lands on whatever binding is stored, never creates one.
        repo.Setup(r => r.TouchIdentityBindingAsync(It.IsAny<string>())).ReturnsAsync(() => stored != null);
        // Insert-only creation (D-456): only onto a UPN without a binding.
        repo.Setup(r => r.TryAddIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()))
            .ReturnsAsync((string upn, string tid, string? oid, string by) =>
            {
                if (stored != null)
                    return false;
                stored = new AdminIdentityBinding { Upn = upn, TenantId = tid, ObjectId = oid ?? string.Empty, BoundBy = by, WrittenAt = Written };
                return true;
            });
        var svc = new AdminIdentityBindingService(
            repo.Object, new MemoryCache(new MemoryCacheOptions()), logger ?? NullLogger<AdminIdentityBindingService>.Instance);
        return (svc, repo);
    }

    private static readonly DateTime PinnedAt = new(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);

    private static AdminIdentityBinding Binding(string tenantId, string objectId = "", string upn = Upn) =>
        new() { Upn = upn, TenantId = tenantId, ObjectId = objectId, ObjectIdPinnedAt = objectId.Length > 0 ? PinnedAt : null, WrittenAt = Written };

    /// <summary>A caller with a token fetched after the binding was written.</summary>
    private static AdminIdentity Caller(string tenantId = HomeTenant, string oid = Oid) => new(Upn, tenantId, oid) { Token = TokenIdentity.Member(FreshIat) };

    private static void VerifyNoPin(Mock<IAdminRepository> repo)
    {
        repo.Verify(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        repo.Verify(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    // ── Verdict matrix ────────────────────────────────────────────────────────────

    [Fact]
    public async Task NullIdentity_IsNeverBound_AndReadsNothing()
    {
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        Assert.False(await svc.IsBoundAsync(null));
        repo.Verify(r => r.GetIdentityBindingAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task NoBindingRow_IsNotBound()
    {
        // A legacy role row without a binding is inert — fail-closed, never "bind whoever shows up first".
        var (svc, _) = Build(stored: null);
        Assert.False(await svc.IsBoundAsync(Caller()));
    }

    [Fact]
    public async Task ForeignTenant_WithMatchingUpn_IsNotBound()
    {
        // The finding's primary exploit: same UPN string minted by another Entra tenant (domain re-registered,
        // or a lookalike verified elsewhere). The tid is the immutable discriminator.
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        Assert.False(await svc.IsBoundAsync(Caller(tenantId: ForeignTenant)));
        // And it must not pin anything onto the real admin's binding.
        VerifyNoPin(repo);
    }

    [Fact]
    public async Task ForeignTenant_AgainstUnpinnedBinding_DoesNotPin()
    {
        // Unpinned binding + foreign-tenant token: tenant mismatch is checked BEFORE the pin, so the
        // attacker cannot "claim" the object-id slot of an admin who has not signed in yet. That also keeps out a
        // guest of another tenant whose token carries no sign of a guest at all.
        var (svc, repo) = Build(Binding(HomeTenant));
        Assert.False(await svc.IsBoundAsync(Caller(tenantId: ForeignTenant)));
        VerifyNoPin(repo);
    }

    [Fact]
    public async Task PinnedBinding_MatchingTidAndOid_IsBound()
    {
        var (svc, _) = Build(Binding(HomeTenant, Oid));
        Assert.True(await svc.IsBoundAsync(Caller()));
    }

    [Fact]
    public async Task PinnedBinding_SameTenantDifferentOid_IsNotBound()
    {
        // UPN recycling inside the home tenant: a User Administrator re-assigns the UPN to another account.
        // Same tid, new oid — refused until an operator explicitly rebinds.
        var (svc, _) = Build(Binding(HomeTenant, Oid));
        Assert.False(await svc.IsBoundAsync(Caller(oid: OtherOid)));
    }

    [Fact]
    public async Task UnpinnedBinding_FirstSignInFromHomeTenant_PinsAndIsBound_ThenEnforced()
    {
        var (svc, repo) = Build(Binding(HomeTenant));

        Assert.True(await svc.IsBoundAsync(Caller()));
        repo.Verify(r => r.TryPinOnSignInAsync(Upn, HomeTenant, Oid, FreshIat), Times.Once);

        // Pinned now: the same account stays bound, any other account in the same tenant is refused.
        Assert.True(await svc.IsBoundAsync(Caller()));
        Assert.False(await svc.IsBoundAsync(Caller(oid: OtherOid)));
        // The pin happened exactly once — later calls verify against the stored (cached) binding. A person never takes the
        // application's pin, which ignores the token's age.
        repo.Verify(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Once);
        repo.Verify(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ConcurrentPin_LostRace_VerifiesAgainstStoredWinner()
    {
        // Two accounts in the home tenant race the first sign-in; the repository's conditional update lets
        // exactly one win. The loser must be judged against what was STORED, never against its own intent.
        var (svc, repo) = Build(Binding(HomeTenant));
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync(Binding(HomeTenant, OtherOid)); // someone else won

        Assert.False(await svc.IsBoundAsync(Caller()));
    }

    [Fact]
    public async Task PinResult_MovedToAnotherTenant_IsNotBound_EvenWithTheCallersObjectId()
    {
        // This instance still holds the binding as unpinned in the caller's tenant. An operator has meanwhile bound the
        // name to another tenant, stating an object id that happens to be the caller's. The stored row decides, its
        // tenant first: the caller signed in from a tenant the binding no longer lives in.
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, repo) = Build(Binding(HomeTenant), logger: logger.Object);
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync(Binding(ForeignTenant, Oid));

        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(Caller()));
        VerifyWarned(logger, $"TENANT MISMATCH for {Upn}: token tid={HomeTenant} bound tid={ForeignTenant}", Times.Once());
        VerifyWarned(logger, "Pinned object id", Times.Never());
    }

    [Fact]
    public async Task PinResult_Null_MeansBindingVanished_IsNotBound()
    {
        // Binding removed between the cached read and the pin (operator DELETE racing the sign-in).
        var (svc, repo) = Build(Binding(HomeTenant));
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync((AdminIdentityBinding?)null);

        Assert.False(await svc.IsBoundAsync(Caller()));
    }

    [Fact]
    public async Task Verdict_IsCached_ButPinInvalidates()
    {
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        Assert.True(await svc.IsBoundAsync(Caller()));
        Assert.True(await svc.IsBoundAsync(Caller()));
        repo.Verify(r => r.GetIdentityBindingAsync(It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task Rebind_InvalidatesCache_SoNewTenantTakesEffectImmediately()
    {
        var (svc, _) = Build(Binding(HomeTenant, Oid));
        Assert.True(await svc.IsBoundAsync(Caller()));

        await svc.RebindAsync(Upn, ForeignTenant, OtherOid, "ga@vendor.example");

        Assert.False(await svc.IsBoundAsync(Caller()));
        Assert.True(await svc.IsBoundAsync(Caller(tenantId: ForeignTenant, oid: OtherOid)));
    }

    // ── A fresh token for an unpinned binding (D-462) ─────────────────────────────

    [Fact]
    public async Task UnpinnedBinding_ATokenFromBeforeTheGrant_NeitherPinsNorBinds_TheNewHoldersTokenDoes()
    {
        // The finding: the UPN changed hands, the operator granted the new holder without an object id, and the previous
        // holder still has a valid token for the name. It is older than the grant's write, so it gets nothing.
        var stored = Binding(HomeTenant);
        var (svc, repo) = Build(stored);
        var previousHolder = Caller(oid: OtherOid) with { Token = TokenIdentity.Member(Written.UtcDateTime.AddMinutes(-30)) };

        Assert.Equal(IdentityBindingCheck.AwaitsFreshToken, await svc.CheckAsync(previousHolder));
        Assert.False(await svc.IsBoundAsync(previousHolder));
        Assert.True(await svc.AwaitsFreshTokenAsync(previousHolder));
        Assert.False(stored.IsObjectIdPinned);
        VerifyNoPin(repo);

        // The new holder's first token after the grant pins; from then on the previous holder is another account.
        Assert.Equal(IdentityBindingCheck.Bound, await svc.CheckAsync(Caller()));
        Assert.Equal(Oid, stored.ObjectId);
        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(previousHolder));
        Assert.False(await svc.AwaitsFreshTokenAsync(previousHolder));
    }

    [Theory]
    [InlineData(-300, IdentityBindingCheck.Bound)]            // fetched right at the write: Entra dates iat five minutes back
    [InlineData(-360, IdentityBindingCheck.Bound)]            // one more minute between the clocks of Entra and storage
    [InlineData(-361, IdentityBindingCheck.AwaitsFreshToken)]
    [InlineData(-86400, IdentityBindingCheck.AwaitsFreshToken)]
    public async Task UnpinnedBinding_TheTokenMustBeIssuedAfterTheWrite_AllowingForEntrasBackdating(int iatSecondsAfterWrite,
        IdentityBindingCheck expected)
    {
        var (svc, _) = Build(Binding(HomeTenant));

        Assert.Equal(expected, await svc.CheckAsync(Caller() with { Token = TokenIdentity.Member(Written.UtcDateTime.AddSeconds(iatSecondsAfterWrite)) }));
    }

    [Fact]
    public async Task ACachedBindingOlderThanTheStoredRow_ThePinJudgesTheStoredRow()
    {
        // Another instance rebound the UPN after this one cached the binding: the token is newer than the cached write but
        // older than the stored one. The repository judges the row it reads, so nothing pins and the caller awaits a newer
        // token instead of taking roles the rebind meant for someone else.
        var (svc, repo) = Build(Binding(HomeTenant));
        var rewritten = Binding(HomeTenant);
        rewritten.WrittenAt = Written.AddHours(1);
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync(rewritten);

        Assert.Equal(IdentityBindingCheck.AwaitsFreshToken, await svc.CheckAsync(Caller()));
        repo.Verify(r => r.TryPinOnSignInAsync(Upn, HomeTenant, Oid, FreshIat), Times.Once);
    }

    [Fact]
    public async Task AnIdentityWithoutAToken_NeverPins_ButIsJudgedAgainstAPinnedBinding()
    {
        // Rebuilt from stored data (an overview, a quota owner): without an iat nothing shows it is the current holder.
        var stored = Binding(HomeTenant);
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, repo) = Build(stored, logger: logger.Object);
        var fromStorage = AdminIdentity.Create(Upn, HomeTenant, Oid)!;

        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(fromStorage));
        Assert.False(await svc.AwaitsFreshTokenAsync(fromStorage));
        Assert.False(stored.IsObjectIdPinned);
        VerifyNoPin(repo);
        // Nobody signed in, so there is nothing to report: no stale token, no external account.
        VerifyWarned(logger, string.Empty, Times.Never());

        Assert.True(await Build(Binding(HomeTenant, Oid)).Svc.IsBoundAsync(fromStorage));
    }

    [Fact]
    public async Task AnApplicationToken_PinsWhateverItsIssueTime()
    {
        // A client id never changes hands, so an application's token from before the grant is still the application's.
        const string appKey = "app:44444444-0000-0000-0000-000000000001";
        var stored = new AdminIdentityBinding { Upn = appKey, TenantId = HomeTenant, ObjectId = "", WrittenAt = Written };
        var (svc, repo) = Build(stored);
        var app = new AdminIdentity(appKey, HomeTenant, Oid) { Token = TokenIdentity.Member(Written.UtcDateTime.AddDays(-1)) };

        Assert.False(await svc.AwaitsFreshTokenAsync(app));
        Assert.Equal(IdentityBindingCheck.Bound, await svc.CheckAsync(app));
        repo.Verify(r => r.TryPinIdentityObjectIdAsync(appKey, HomeTenant, Oid), Times.Once);
        repo.Verify(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    [Fact]
    public async Task AwaitsFreshToken_OnlyForAnOlderPersonTokenAgainstTheCallersOwnUnpinnedBinding()
    {
        var old = Written.UtcDateTime.AddMinutes(-30);

        Assert.True(await Build(Binding(HomeTenant)).Svc.AwaitsFreshTokenAsync(Caller() with { Token = TokenIdentity.Member(old) }));

        Assert.False(await Build(Binding(HomeTenant)).Svc.AwaitsFreshTokenAsync(Caller()));
        Assert.False(await Build(Binding(HomeTenant, Oid)).Svc.AwaitsFreshTokenAsync(Caller() with { Token = TokenIdentity.Member(old) }));
        Assert.False(await Build(Binding(ForeignTenant)).Svc.AwaitsFreshTokenAsync(Caller() with { Token = TokenIdentity.Member(old) }));
        Assert.False(await Build(stored: null).Svc.AwaitsFreshTokenAsync(Caller() with { Token = TokenIdentity.Member(old) }));
        Assert.False(await Build(Binding(HomeTenant)).Svc.AwaitsFreshTokenAsync(Caller() with { Token = TokenIdentity.Member(null) }));
        Assert.False(await Build(Binding(HomeTenant)).Svc.AwaitsFreshTokenAsync(null));
    }

    [Fact]
    public async Task AnOlderToken_IsLoggedOncePerWindow_NotOnEveryRequest()
    {
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, _) = Build(Binding(HomeTenant), logger: logger.Object);
        var caller = Caller() with { Token = TokenIdentity.Member(Written.UtcDateTime.AddMinutes(-30)) };

        for (var i = 0; i < 3; i++)
            Assert.Equal(IdentityBindingCheck.AwaitsFreshToken, await svc.CheckAsync(caller));

        VerifyStaleTokenLogged(logger, Times.Once());
        Assert.Equal(TimeSpan.FromMinutes(15), AdminIdentityBindingService.RefusedPinLogWindow);
    }

    [Fact]
    public async Task TheFreshTokenAnswerOfAuthMeAndAuthMcp_ReportsTheOldTokenInTheSameWindow()
    {
        // The 401 comes before any role check, and an account with nothing but an MCP row meets no other check that
        // would report its old token.
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, _) = Build(Binding(HomeTenant), logger: logger.Object);
        var caller = Caller() with { Token = TokenIdentity.Member(Written.UtcDateTime.AddMinutes(-30)) };

        Assert.True(await svc.AwaitsFreshTokenAsync(caller));
        Assert.True(await svc.AwaitsFreshTokenAsync(caller));
        VerifyStaleTokenLogged(logger, Times.Once());

        Assert.Equal(IdentityBindingCheck.AwaitsFreshToken, await svc.CheckAsync(caller));
        VerifyStaleTokenLogged(logger, Times.Once());
    }

    [Fact]
    public async Task TheFreshTokenAnswer_IsThePinsVerdict_OnAStoredRowNewerThanTheCachedOne()
    {
        // A grant's stamp or a rebind on another instance after this one cached the binding: the token follows the cached
        // write, not the stored one. The answer is the pin's, which judges the stored row, so auth/me and auth/mcp ask for a
        // newer token instead of answering without the roles the pin refused (and running their side effects on that).
        var (svc, repo) = Build(Binding(HomeTenant));
        var rewritten = Binding(HomeTenant);
        rewritten.WrittenAt = Written.AddHours(1);
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync(rewritten);

        Assert.True(await svc.AwaitsFreshTokenAsync(Caller()));
        repo.Verify(r => r.TryPinOnSignInAsync(Upn, HomeTenant, Oid, FreshIat), Times.Once);
    }

    [Fact]
    public async Task TheFreshTokenAnswer_PinsATokenThatFollowsTheWrite_SoEveryRoleBehindItResolves()
    {
        var stored = Binding(HomeTenant);
        var (svc, _) = Build(stored);

        Assert.False(await svc.AwaitsFreshTokenAsync(Caller()));
        Assert.Equal(Oid, stored.ObjectId);
        Assert.Equal(IdentityBindingCheck.Bound, await svc.CheckAsync(Caller()));
    }

    private static void VerifyStaleTokenLogged(Mock<ILogger<AdminIdentityBindingService>> logger, Times times)
        => VerifyWarned(logger, "STALE TOKEN", times);

    /// <summary>Warnings whose text contains <paramref name="text"/>; the empty text counts every Warning.</summary>
    private static void VerifyWarned(Mock<ILogger<AdminIdentityBindingService>> logger, string text, Times times)
        => logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state != null && state.ToString()!.Contains(text)),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    // ── The first pin is for a member of the bound tenant ─────────────────────────

    /// <summary>The name Entra gives a guest in the tenant it is a guest of, as its token carries it.</summary>
    private const string GuestUpn = "Admin_partner.example#EXT#@vendor.example";

    /// <summary>
    /// Tokens that do not show a member of their tenant: the name presented, and the claim that says so (none: the name
    /// itself does).
    /// </summary>
    public static TheoryData<string, string?, string?> ExternalTokens => new()
    {
        { Upn, "acct", "1" },                                                  // Entra's guest flag
        { Upn, "idp", $"https://sts.windows.net/{ForeignTenant}/" },           // signed in by another Entra tenant
        { Upn, "idp", "mail" },                                                // email one-time passcode
        { Upn, "idp", "http://adfs.partner.example/adfs/services/trust" },     // a federated SAML or WS-Fed provider
        { GuestUpn, null, null },                                              // a guest's name in the tenant it visits
    };

    /// <summary>The identity of a validated token, issued after the binding's last write.</summary>
    private static AdminIdentity FromToken(string upn, string? claimType = null, string? claimValue = null, string oid = Oid,
        string tenantId = HomeTenant)
    {
        var claims = new List<Claim>
        {
            new("tid", tenantId), new("oid", oid), new("upn", upn),
            new("iat", new DateTimeOffset(FreshIat).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
        };
        if (claimType != null)
            claims.Add(new Claim(claimType, claimValue!));
        return AdminIdentity.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")))!;
    }

    [Theory]
    [MemberData(nameof(ExternalTokens))]
    public async Task UnpinnedBinding_AnAccountItsTokenDoesNotShowAsAMember_NeitherPinsNorBinds(string upn, string? claimType, string? claimValue)
    {
        // A grant without an object id leaves the binding waiting in the tenant Microsoft Entra names for the name's
        // domain. A guest of that tenant, or an account another identity provider signed in, presents the name with a
        // token issued after the grant. It is not the member the name was granted to, so it takes nothing.
        var external = FromToken(upn, claimType, claimValue);
        var stored = Binding(HomeTenant, upn: external.Upn);
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, repo) = Build(stored, logger: logger.Object);

        Assert.True(external.MayBeExternal);
        for (var i = 0; i < 3; i++)
            Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(external));
        Assert.False(await svc.IsBoundAsync(external));
        // A newer token would change nothing, so auth/me and auth/mcp never ask for one.
        Assert.False(await svc.AwaitsFreshTokenAsync(external));
        Assert.False(stored.IsObjectIdPinned);
        VerifyNoPin(repo);
        VerifyWarned(logger, "EXTERNAL IDENTITY", Times.Once());
        // The log names the sign that decided, so a member whose token only looks external is told apart from a guest.
        VerifyWarned(logger, $"does not show a member of that tenant ({ExpectedSignal(claimType, claimValue)})", Times.Once());
    }

    /// <summary>The signal the log names for one of <see cref="ExternalTokens"/>.</summary>
    private static string ExpectedSignal(string? claimType, string? claimValue) => claimType switch
    {
        "acct" => "acct=1",
        "idp" => "idp=" + claimValue,
        _ => "#EXT#",
    };

    [Fact]
    public async Task UnpinnedBinding_AfterAnExternalAccountWasRefused_TheMemberOfTheNameStillPins()
    {
        var stored = Binding(HomeTenant);
        var (svc, repo) = Build(stored);
        var guest = FromToken(Upn, "acct", "1");

        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(guest));
        Assert.Equal(IdentityBindingCheck.Bound, await svc.CheckAsync(Caller(oid: OtherOid)));

        Assert.Equal(OtherOid, stored.ObjectId);
        repo.Verify(r => r.TryPinOnSignInAsync(Upn, HomeTenant, OtherOid, FreshIat), Times.Once);
        // From then on the guest is simply another account under the name.
        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(guest));
    }

    [Theory]
    [MemberData(nameof(ExternalTokens))]
    public async Task ABindingAnOperatorPinnedToTheObjectId_BindsAnExternalAccount(string upn, string? claimType, string? claimValue)
    {
        // The one way such an account gets a cross-tenant role: an operator stated its tenant and its object id.
        var external = FromToken(upn, claimType, claimValue);
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, repo) = Build(Binding(HomeTenant, Oid, external.Upn), logger: logger.Object);

        Assert.Equal(IdentityBindingCheck.Bound, await svc.CheckAsync(external));
        // Another external account of the tenant under the name is another account, as it is for members.
        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(FromToken(upn, claimType, claimValue, OtherOid)));
        VerifyNoPin(repo);
        VerifyWarned(logger, "EXTERNAL IDENTITY", Times.Never());
    }

    [Fact]
    public async Task UnpinnedBinding_AnExternalAccountWithATokenFromBeforeTheGrant_IsNotAskedForANewerOne()
    {
        // Both reasons apply. A newer token would not help, so the answer is the plain refusal and the log names the
        // reason that stays.
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, repo) = Build(Binding(HomeTenant), logger: logger.Object);
        var external = Caller() with { Token = TokenIdentity.External(Written.UtcDateTime.AddMinutes(-30)) };

        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(external));
        Assert.False(await svc.AwaitsFreshTokenAsync(external));
        VerifyNoPin(repo);
        VerifyWarned(logger, "EXTERNAL IDENTITY", Times.Once());
        VerifyStaleTokenLogged(logger, Times.Never());
    }

    [Fact]
    public async Task EachExternalAccount_IsLoggedOncePerWindow()
    {
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, _) = Build(Binding(HomeTenant), logger: logger.Object);

        foreach (var oid in new[] { Oid, OtherOid, Oid, OtherOid })
            Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(FromToken(Upn, "acct", "1", oid)));

        VerifyWarned(logger, "EXTERNAL IDENTITY", Times.Exactly(2));
    }

    [Fact]
    public async Task AGuestWhoseTokenShowsNoSign_SignedInToAnotherTenant_GetsNothingFromTheBindingInTheNamesTenant()
    {
        // The binding lives where Microsoft Entra says the name's domain belongs. A token from any other tenant never
        // matches it, whatever the token says or leaves out about its account.
        var stored = Binding(HomeTenant);
        var (svc, repo) = Build(stored);
        var guest = FromToken(Upn, tenantId: ForeignTenant);

        Assert.False(guest.MayBeExternal);
        Assert.Equal(IdentityBindingCheck.NotBound, await svc.CheckAsync(guest));
        Assert.False(stored.IsObjectIdPinned);
        VerifyNoPin(repo);
    }

    // ── Grant-time binding (EnsureBoundAsync) ─────────────────────────────────────

    [Fact]
    public async Task Ensure_NoExistingBinding_CreatesIt()
    {
        var (svc, repo) = Build(stored: null);
        var b = await svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example");
        Assert.Equal(HomeTenant, b.TenantId);
        Assert.False(b.IsObjectIdPinned);
        repo.Verify(r => r.TryAddIdentityBindingAsync(Upn, HomeTenant, null, "ga@vendor.example"), Times.Once);
        repo.Verify(r => r.UpsertIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_ABindingCreatedMeanwhile_IsCheckedNeverOverwritten()
    {
        // The first read finds nothing; another writer (a UPN-change move, a parallel grant) creates a
        // binding for another tenant before our insert. The insert loses, and the grant checks the winner.
        var (svc, repo) = Build(stored: null);
        var reads = 0;
        repo.Setup(r => r.GetIdentityBindingAsync(It.IsAny<string>()))
            .ReturnsAsync(() => reads++ == 0 ? null : Binding(ForeignTenant, Oid));
        repo.Setup(r => r.TryAddIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()))
            .ReturnsAsync(false);

        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example"));
        repo.Verify(r => r.UpsertIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_APinByAnotherAccountDuringTheUpgrade_Conflicts()
    {
        var (svc, repo) = Build(Binding(HomeTenant));
        repo.Setup(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(Binding(HomeTenant, "ffffffff-0000-0000-0000-00000000000f"));

        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, HomeTenant, Oid, "ga@vendor.example"));
    }

    [Fact]
    public async Task Ensure_SameTenant_KeepsExistingPin_NoWrite()
    {
        // A second grant (another managed tenant / a group) for an already-bound UPN is a no-op on the binding.
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        var b = await svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example");
        Assert.Equal(Oid, b.ObjectId);
        repo.Verify(r => r.UpsertIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_SameTenant_UnpinnedThenObjectIdSupplied_Upgrades()
    {
        var (svc, repo) = Build(Binding(HomeTenant));
        var b = await svc.EnsureBoundAsync(Upn, HomeTenant, Oid, "ga@vendor.example");
        Assert.Equal(Oid, b.ObjectId);
        // A conditional pin, never a replace: whatever won a concurrent pin is what the grant compares.
        repo.Verify(r => r.TryPinIdentityObjectIdAsync(Upn, HomeTenant, Oid), Times.Once);
        repo.Verify(r => r.UpsertIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_DifferentTenant_Conflicts_NeverRehomes()
    {
        // A grant must not be a covert rebind: moving a UPN to another tenant is an explicit PUT.
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, ForeignTenant, null, "ga@vendor.example"));
        repo.Verify(r => r.UpsertIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_DifferentTenant_OnAPinnedBinding_NamesThePinInsteadOfAskingForARebind()
    {
        // An operator bound this account by tenant id and object id, outside the tenant of the name's domain. A later
        // grant with the name alone resolves to the domain's tenant, and its refusal must not read like "rebind it".
        var (svc, _) = Build(Binding(HomeTenant, Oid));

        var conflict = await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, ForeignTenant, null, "ga@vendor.example"));

        Assert.Equal(
            $"{Upn} is bound to the account with object id {Oid} in tenant {HomeTenant}, not to tenant {ForeignTenant}. "
            + "To grant to that account, state its tenant id and object id; a rebind hands the name and every role under it to another account",
            conflict.Message);
    }

    [Fact]
    public async Task Ensure_DifferentTenant_OnAnUnpinnedBinding_AsksForARebind()
    {
        // Nobody has signed in under the name yet, so there is no account a rebind would take anything from.
        var (svc, _) = Build(Binding(HomeTenant));

        var conflict = await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, ForeignTenant, null, "ga@vendor.example"));

        Assert.Equal($"{Upn} is already bound to tenant {HomeTenant}; rebind explicitly to move it to {ForeignTenant}", conflict.Message);
    }

    [Theory]
    [InlineData(null, "(not pinned yet)")]
    [InlineData(Oid, Oid)]
    public async Task Ensure_ANewBinding_IsLoggedWithItsTenantItsPinAndWhoCausedIt(string? objectId, string pin)
    {
        // The one trail every grant shares: an MCP user grant, for one, writes nothing else that reaches the logs.
        var logger = new Mock<ILogger<AdminIdentityBindingService>>();
        var (svc, _) = Build(stored: null, logger: logger.Object);

        await svc.EnsureBoundAsync(Upn, HomeTenant, objectId, "ga@vendor.example");
        // A second grant under the name keeps the binding: nothing new to report.
        await svc.EnsureBoundAsync(Upn, HomeTenant, objectId, "ga@vendor.example");

        VerifyWarned(logger, $"NEW BINDING for {Upn}: tenant {HomeTenant}, object id {pin}, by ga@vendor.example", Times.Once());
        VerifyWarned(logger, "NEW BINDING", Times.Once());
    }

    [Fact]
    public async Task Ensure_DifferentPinnedObjectId_Conflicts()
    {
        var (svc, _) = Build(Binding(HomeTenant, Oid));
        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, HomeTenant, OtherOid, "ga@vendor.example"));
    }

    [Fact]
    public async Task Ensure_NormalizesCase()
    {
        var (svc, repo) = Build(stored: null);
        await svc.EnsureBoundAsync("Admin@Vendor.Example", HomeTenant.ToUpperInvariant(), Oid.ToUpperInvariant(), "ga@vendor.example");
        repo.Verify(r => r.TryAddIdentityBindingAsync(Upn, HomeTenant, Oid, "ga@vendor.example"), Times.Once);
    }

    // ── Grants pin only what an operator supplied; bindings live as long as their roles (D-458) ──

    [Fact]
    public async Task Ensure_TheSignInHistoryNeverPinsAFreshBinding()
    {
        // The finding's second test: the newest sign-in under the name may be its previous holder's.
        var (svc, repo) = Build(stored: null);

        var b = await svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example", new SignInHint(Oid, PinnedAt));

        Assert.False(b.IsObjectIdPinned);
        repo.Verify(r => r.TryAddIdentityBindingAsync(Upn, HomeTenant, null, "ga@vendor.example"), Times.Once);
        repo.Verify(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_TheSignInHistoryNeverPinsAnUnpinnedBinding()
    {
        var (svc, repo) = Build(Binding(HomeTenant));

        var b = await svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example", new SignInHint(Oid, PinnedAt));

        Assert.False(b.IsObjectIdPinned);
        repo.Verify(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ensure_APinnedBindingWhoseNameAnotherAccountSignedInWithAfterThePin_Conflicts()
    {
        var (svc, _) = Build(Binding(HomeTenant, Oid));

        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example", new SignInHint(OtherOid, PinnedAt.AddMinutes(1))));
        Assert.Equal(Oid, (await svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example", new SignInHint(Oid, PinnedAt.AddDays(1)))).ObjectId);
    }

    [Fact]
    public async Task Ensure_ASignInFromBeforeThePinSaysNothing()
    {
        // An operator rebound the name to the account that holds it now (or the account moved to it): the previous
        // holder's older sign-ins must not refuse every grant until the new holder signs in.
        var (svc, _) = Build(Binding(HomeTenant, Oid));

        var b = await svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example", new SignInHint(OtherOid, PinnedAt.AddMinutes(-1)));

        Assert.Equal(Oid, b.ObjectId);
    }

    [Fact]
    public async Task Ensure_APinWithoutADateLosesToAnyOtherSignIn()
    {
        var stored = Binding(HomeTenant, Oid);
        stored.ObjectIdPinnedAt = null;
        var (svc, _) = Build(stored);

        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example", new SignInHint(OtherOid, PinnedAt.AddYears(-1))));
    }

    [Fact]
    public async Task Ensure_RowsWithoutABinding_RefuseANewBindingInsteadOfUnlockingThem()
    {
        // A wiped binding (offboarded home tenant, hand edit) leaves rows behind: a new binding would hand them to
        // whoever signs in next.
        var (svc, repo) = Build(stored: null, crossTenantRowTables: new[] { "GlobalAdmins" });

        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => svc.EnsureBoundAsync(Upn, HomeTenant, null, "ga@vendor.example"));
        repo.Verify(r => r.TryAddIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task EnsureStillBound_CreatesABindingReleasedWhileTheGrantWroteItsRow()
    {
        var (svc, repo) = Build(stored: null);

        await svc.EnsureStillBoundAsync(Upn, HomeTenant, null, "ga@vendor.example");
        await svc.EnsureStillBoundAsync(Upn, HomeTenant, null, "ga@vendor.example");

        repo.Verify(r => r.TryAddIdentityBindingAsync(Upn, HomeTenant, null, "ga@vendor.example"), Times.Once);
    }

    [Fact]
    public async Task EnsureStillBound_StampsTheBindingSoARacingReleaseLoses()
    {
        var (svc, repo) = Build(Binding(HomeTenant, Oid));

        await svc.EnsureStillBoundAsync("Admin@Vendor.Example", HomeTenant, null, "ga@vendor.example");

        repo.Verify(r => r.TouchIdentityBindingAsync(Upn), Times.Once);
        repo.Verify(r => r.TryAddIdentityBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task EnsureStillBound_ForgetsTheCachedBinding_BecauseTheStampIsAWriteToo()
    {
        // An unpinned binding waits for a token issued after its last write (D-462), and the stamp is one: this instance
        // reads the binding again instead of judging tokens against the write before it.
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        Assert.True(await svc.IsBoundAsync(Caller()));

        await svc.EnsureStillBoundAsync(Upn, HomeTenant, null, "ga@vendor.example");
        Assert.True(await svc.IsBoundAsync(Caller()));

        repo.Verify(r => r.GetIdentityBindingAsync(Upn), Times.Exactly(2));
    }

    [Fact]
    public async Task ReleaseIfUnused_LeavesTheDecisionToTheRepositoryCheckAndForgetsTheCachedBinding()
    {
        var (svc, repo) = Build(Binding(HomeTenant, Oid));
        Assert.True(await svc.IsBoundAsync(Caller()));
        repo.Setup(r => r.RemoveIdentityBindingIfUnusedAsync(Upn, null)).ReturnsAsync(true);
        repo.Setup(r => r.GetIdentityBindingAsync(It.IsAny<string>())).ReturnsAsync((AdminIdentityBinding?)null);

        await svc.ReleaseIfUnusedAsync("Admin@Vendor.Example");

        repo.Verify(r => r.RemoveIdentityBindingIfUnusedAsync(Upn, null), Times.Once);
        Assert.False(await svc.IsBoundAsync(Caller()));
    }

    [Fact]
    public async Task RemoveLeftovers_RemovesOnlyWhatIsOlderThanAnHour()
    {
        var (svc, repo) = Build(stored: null);
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var before = now - AdminIdentityBindingService.LeftoverMinAge;
        repo.Setup(r => r.GetAllIdentityBindingsAsync()).ReturnsAsync(new List<AdminIdentityBinding>
        {
            Binding(HomeTenant, Oid),
            new() { Upn = "other@vendor.example", TenantId = HomeTenant },
        });
        repo.Setup(r => r.RemoveIdentityBindingIfUnusedAsync(Upn, before)).ReturnsAsync(true);
        repo.Setup(r => r.RemoveIdentityBindingIfUnusedAsync("other@vendor.example", before)).ReturnsAsync(false);
        repo.Setup(r => r.RemoveRowsWithoutBindingAsync(before)).ReturnsAsync(new[] { "McpUsers McpUsers/gone@vendor.example" });

        Assert.Equal(2, await svc.RemoveLeftoversAsync(now));
        repo.Verify(r => r.RemoveRowsWithoutBindingAsync(before), Times.Once);
    }

    // ── AdminIdentity construction ────────────────────────────────────────────────

    [Theory]
    [InlineData(null, HomeTenant, Oid)]
    [InlineData(Upn, "", Oid)]
    [InlineData(Upn, HomeTenant, "  ")]
    public void AdminIdentity_Create_RequiresAllThree(string? upn, string? tid, string? oid)
        => Assert.Null(AdminIdentity.Create(upn, tid, oid));

    [Fact]
    public void AdminIdentity_Create_Lowercases()
    {
        var id = AdminIdentity.Create("Admin@Vendor.Example", HomeTenant.ToUpperInvariant(), Oid.ToUpperInvariant());
        Assert.Equal(new AdminIdentity(Upn, HomeTenant, Oid), id);
    }
}
