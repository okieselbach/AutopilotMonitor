using System.Globalization;
using System.Security.Claims;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// End-to-end authorization effect of identity binding through <see cref="PolicyEnforcementMiddleware"/>:
/// a validly-signed token from a FOREIGN Entra tenant (the API accepts every tenant) whose upn matches a
/// GlobalAdmins / DelegatedAdmins row must resolve NO platform or delegated role — and likewise a token
/// from the home tenant under a different object id, a token without an oid, and any UPN whose role row
/// has no binding at all. Also pins the ordering inside <see cref="DelegatedAdminService"/>: binding is
/// checked before the Pro entitlement gate, and an unbound caller never triggers the edition lookup.
/// </summary>
public class AdminIdentityBindingAuthorizationTests
{
    private const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    private const string AttackerTenant = "22222222-2222-2222-2222-222222222222";
    private const string ManagedTenant = "33333333-3333-3333-3333-333333333333";
    private const string GaUpn = "cloudadmin@vendor.example";
    private const string MspUpn = "msp@partner.example";
    private const string Oid = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";
    private const string OtherOid = "bbbbbbbb-2222-2222-2222-bbbbbbbbbbbb";

    /// <summary>When the binding was last written (its Table Timestamp).</summary>
    private static readonly DateTimeOffset Written = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A token fetched after <see cref="Written"/>.</summary>
    private static readonly DateTimeOffset FreshIat = Written.AddMinutes(10);

    private sealed class Harness
    {
        public required PolicyEnforcementMiddleware Middleware { get; init; }
        public required Mock<IAdminRepository> Repo { get; init; }
    }

    /// <param name="configs">The stored tenant configurations; a tenant without one is not onboarded.</param>
    private static Harness Build(AdminIdentityBinding? binding, string? globalRole = null, string? delegatedTenant = null,
        TenantConfiguration[]? configs = null)
    {
        var repo = new Mock<IAdminRepository>();
        repo.Setup(r => r.GetGlobalRoleAsync(It.IsAny<string>())).ReturnsAsync(globalRole);
        repo.Setup(r => r.GetTenantMemberAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((TenantMember?)null);
        repo.Setup(r => r.GetDelegatedTenantsAsync(It.IsAny<string>())).ReturnsAsync(
            delegatedTenant == null
                ? new List<DelegatedAdminEntry>()
                : new List<DelegatedAdminEntry>
                {
                    new()
                    {
                        Upn = MspUpn, TenantId = delegatedTenant.ToLowerInvariant(),
                        Role = Constants.DelegatedRoles.DelegatedReader, IsEnabled = true,
                        Status = Constants.DelegatedStatus.Active, Source = Constants.DelegatedSource.OperatorGranted,
                    },
                });
        repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(It.IsAny<string>())).ReturnsAsync(new List<TenantGroupAssignment>());
        repo.Setup(r => r.GetIdentityBindingAsync(It.IsAny<string>())).ReturnsAsync(() => binding);
        repo.Setup(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string _, string tid, string oid) =>
            {
                if (binding != null && !binding.IsObjectIdPinned && binding.TenantId == tid)
                    binding.ObjectId = oid;
                return binding;
            });
        repo.Setup(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync((string _, string tid, string oid, DateTime issuedAt) =>
            {
                if (binding != null && !binding.IsObjectIdPinned && binding.TenantId == tid && TokenFreshness.IssuedAfter(issuedAt, binding.WrittenAt))
                    binding.ObjectId = oid;
                return binding;
            });

        var configRepo = new Mock<IConfigRepository>();
        configRepo.Setup(r => r.GetTenantConfigurationAsync(It.IsAny<string>())).ReturnsAsync((string tenantId) =>
            configs?.FirstOrDefault(c => string.Equals(c.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)));

        var cache = new MemoryCache(new MemoryCacheOptions());
        var bindings = new AdminIdentityBindingService(repo.Object, cache, NullLogger<AdminIdentityBindingService>.Instance);
        var globalAdmin = new GlobalAdminService(repo.Object, bindings, cache, NullLogger<GlobalAdminService>.Instance);
        var delegatedAdmin = new DelegatedAdminService(
            repo.Object, bindings,
            new StubTenantEntitlementService(TenantEdition.Pro),
            cache, NullLogger<DelegatedAdminService>.Instance);
        var tenantAdmins = new TenantAdminsService(repo.Object, cache, NullLogger<TenantAdminsService>.Instance);
        var tenantConfig = new TenantConfigurationService(configRepo.Object, NullLogger<TenantConfigurationService>.Instance, cache);

        return new Harness
        {
            Middleware = new PolicyEnforcementMiddleware(
                NullLogger<PolicyEnforcementMiddleware>.Instance, globalAdmin, delegatedAdmin, bindings,
                new TenantMemberRoleResolver(tenantAdmins, tenantConfig), tenantConfig,
                new RecordingDenialReporter()),
            Repo = repo,
        };
    }

    /// <summary>
    /// A validated token; issued after the binding's last write unless <paramref name="issuedAt"/> says otherwise, a
    /// member's unless <paramref name="extra"/> adds a claim that says otherwise.
    /// </summary>
    private static ClaimsPrincipal Token(string tenantId, string upn, string? oid = Oid, DateTimeOffset? issuedAt = null,
        Claim? extra = null)
    {
        var claims = new List<Claim>
        {
            new("tid", tenantId), new("upn", upn),
            new("iat", (issuedAt ?? FreshIat).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
        };
        if (oid != null) claims.Add(new Claim("oid", oid));
        if (extra != null) claims.Add(extra);
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static AdminIdentityBinding Bound(string upn, string tenantId, string objectId = Oid)
        => new() { Upn = upn, TenantId = tenantId, ObjectId = objectId, WrittenAt = Written };

    private static void VerifyNoPin(Harness h)
    {
        h.Repo.Verify(r => r.TryPinIdentityObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        h.Repo.Verify(r => r.TryPinOnSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    // ── Global Admin tier ─────────────────────────────────────────────────────────

    [Fact]
    public async Task BoundGlobalAdmin_FromHomeTenant_IsAdmitted()
    {
        var h = Build(Bound(GaUpn, HomeTenant), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn));
        Assert.True(r.Allowed);
        Assert.True(r.Context!.IsGlobalAdmin);
    }

    [Theory]
    [InlineData("GET", "/api/global/raw/tables")]       // GlobalAdminOnly — raw table dump incl. tenant secrets
    [InlineData("POST", "/api/auth/global-admins")]     // GlobalAdminOnly — persist access
    [InlineData("GET", "/api/config/all")]              // GlobalReadOrDelegatedSubset
    [InlineData("GET", "/api/auth/global-admins")]      // GlobalReadOrAdmin
    public async Task ForeignTenantToken_WithGlobalAdminUpn_IsDenied(string method, string path)
    {
        // The finding: attacker registers the lapsed GA domain in their own tenant, creates the same UPN,
        // signs in (any tenant is accepted) — the token is genuine, only the tid differs.
        var h = Build(Bound(GaUpn, HomeTenant), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var r = await h.Middleware.DecideAsync(method, path, null, Token(AttackerTenant, GaUpn));
        Assert.False(r.Allowed, $"{method} {path} must deny a foreign-tenant token even with a matching GA UPN");
    }

    [Fact]
    public async Task ForeignTenantToken_WithGlobalAdminUpn_CannotReachAnotherTenant()
    {
        // Cross-tenant read on a tenant-scoped route: no GlobalScope ⇒ the cross-tenant guard blocks.
        var h = Build(Bound(GaUpn, HomeTenant), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var r = await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, Token(AttackerTenant, GaUpn));
        Assert.False(r.Allowed);
    }

    [Fact]
    public async Task HomeTenantToken_DifferentObjectId_IsDenied()
    {
        // UPN recycled inside the home tenant (User Administrator re-assigns it to another account).
        var h = Build(Bound(GaUpn, HomeTenant, Oid), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, OtherOid));
        Assert.False(r.Allowed);
    }

    [Fact]
    public async Task TokenWithoutObjectId_ResolvesNoPlatformRole()
    {
        var h = Build(Bound(GaUpn, HomeTenant), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, oid: null));
        Assert.False(r.Allowed);
    }

    [Fact]
    public async Task UnboundGlobalAdminRow_IsInert()
    {
        // Legacy row, no binding yet: fail-closed until the operator seeds the binding — never "first come".
        var h = Build(binding: null, globalRole: Constants.GlobalRoles.GlobalAdmin);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn))).Allowed);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(AttackerTenant, GaUpn))).Allowed);
    }

    [Fact]
    public async Task UnpinnedBinding_HomeTenantFirstSignIn_Pins_ThenForeignAndRecycledAreDenied()
    {
        var h = Build(Bound(GaUpn, HomeTenant, objectId: ""), globalRole: Constants.GlobalRoles.GlobalAdmin);

        // First sign-in from the bound tenant pins the oid and is admitted.
        Assert.True((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, Oid))).Allowed);
        h.Repo.Verify(r => r.TryPinOnSignInAsync(GaUpn, HomeTenant, Oid, FreshIat.UtcDateTime), Times.Once);

        // From then on: same account ok, another account in the home tenant denied, foreign tenant denied.
        Assert.True((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, Oid))).Allowed);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, OtherOid))).Allowed);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(AttackerTenant, GaUpn, Oid))).Allowed);
    }

    [Fact]
    public async Task UnpinnedBinding_ForeignTenantCannotClaimThePin()
    {
        var h = Build(Bound(GaUpn, HomeTenant, objectId: ""), globalRole: Constants.GlobalRoles.GlobalAdmin);

        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(AttackerTenant, GaUpn, OtherOid))).Allowed);
        VerifyNoPin(h);

        // The real admin still gets the pin afterwards.
        Assert.True((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, Oid))).Allowed);
    }

    [Fact]
    public async Task UnpinnedBinding_APreviousHoldersTokenFromBeforeTheGrant_ResolvesNoPlatformRole()
    {
        // D-462, the finding as reported: the UPN changed hands inside the home tenant, the operator granted the new holder
        // without an object id, and the previous holder still has a token for the name from before the grant.
        var h = Build(Bound(GaUpn, HomeTenant, objectId: ""), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var previousHolder = Token(HomeTenant, GaUpn, OtherOid, issuedAt: Written.AddMinutes(-30));

        var raw = await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, previousHolder);
        Assert.False(raw.Allowed);
        // The GlobalAdminOnly surface keeps its 403 and its privileged-denial report for a token the binding predates: the
        // portal and the MCP client reach it only after auth/me or auth/mcp asked for the new token.
        Assert.True(PolicyEnforcementMiddleware.IsPrivilegedDenial(raw));
        Assert.False((await h.Middleware.DecideAsync("POST", "/api/auth/global-admins", null, previousHolder)).Allowed);
        VerifyNoPin(h);

        // The new holder's first token after the grant pins the binding; the old token stays without a role.
        Assert.True((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, Oid))).Allowed);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, previousHolder)).Allowed);
    }

    [Fact]
    public async Task UnpinnedBinding_APreviousHoldersTokenFromBeforeTheGrant_ResolvesNoDelegatedScope()
    {
        var h = Build(Bound(MspUpn, HomeTenant, objectId: ""), delegatedTenant: ManagedTenant);
        var previousHolder = Token(HomeTenant, MspUpn, OtherOid, issuedAt: Written.AddMinutes(-30));

        Assert.False((await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, previousHolder)).Allowed);
        VerifyNoPin(h);
        Assert.True((await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, Token(HomeTenant, MspUpn, Oid))).Allowed);
    }

    // ── View as: a token the binding predates is asked for a new one (D-462) ──

    [Fact]
    public async Task ViewAs_ByAGlobalAdminWhoseTokenPredatesTheBinding_AsksForANewTokenInsteadOfRefusing()
    {
        // auth/me carries the view-as headers: a 403 here would hide the 401 that makes the portal fetch the token the role
        // needs, drop the view and report a privileged denial against the Global Admin.
        var h = Build(Bound(GaUpn, HomeTenant, objectId: ""), globalRole: Constants.GlobalRoles.GlobalAdmin,
            configs: new[] { new TenantConfiguration { TenantId = ManagedTenant } });
        var viewAs = new ViewAsTarget(ManagedTenant, Constants.TenantRoles.Viewer);

        var old = await h.Middleware.DecideAsync("GET", "/api/auth/me", null,
            Token(HomeTenant, GaUpn, Oid, issuedAt: Written.AddMinutes(-30)), viewAs: viewAs);

        Assert.Equal(401, old.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.FreshTokenRequired, old.ErrorCode);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(old, viewAsRequested: true));
        VerifyNoPin(h);
        // An MCP call never views as a member, whatever its token: a new one would change nothing.
        Assert.Equal(Constants.ApiErrorCodes.ViewAsNotAllowed, (await h.Middleware.DecideAsync("GET", "/api/auth/me", null,
            Token(HomeTenant, GaUpn, Oid, issuedAt: Written.AddMinutes(-30)), isMcpClient: true, viewAs: viewAs)).ErrorCode);
        Assert.True((await h.Middleware.DecideAsync("GET", "/api/auth/me", null, Token(HomeTenant, GaUpn, Oid), viewAs: viewAs)).Allowed);
    }

    [Fact]
    public async Task TheRequestContext_CarriesWhatTheTokenSays_IntoTheIdentityBuiltFromIt()
    {
        // SignalR group joins and the health check build the caller from the request context: without the token's issue
        // time there, an unpinned binding could never admit them (D-462), and without what the token says about its
        // account, a guest could pin one through them.
        var h = Build(Bound(GaUpn, HomeTenant), globalRole: Constants.GlobalRoles.GlobalAdmin);

        var member = (await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn))).Context!;
        var guest = (await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null,
            Token(HomeTenant, GaUpn, extra: new Claim("acct", "1")))).Context!;

        Assert.Equal(new TokenFacts(FreshIat.UtcDateTime, ExternalSignal: null), AdminIdentity.FromRequestContext(member)!.Token);
        Assert.Equal(new TokenFacts(FreshIat.UtcDateTime, ExternalSignal: "acct=1"), AdminIdentity.FromRequestContext(guest)!.Token);
    }

    // ── The first pin is for a member of the bound tenant ─────────────────────────

    [Theory]
    [InlineData("acct", "1")]                                                    // a guest of the bound tenant
    [InlineData("idp", "https://sts.windows.net/" + AttackerTenant + "/")]       // signed in by another Entra tenant
    [InlineData("idp", "http://adfs.partner.example/adfs/services/trust")]       // signed in by a federated provider
    public async Task UnpinnedBinding_AnAccountExternalToTheBoundTenant_ResolvesNoRole_AndLeavesThePinToTheMember(string claimType, string claimValue)
    {
        var h = Build(Bound(GaUpn, HomeTenant, objectId: ""), globalRole: Constants.GlobalRoles.GlobalAdmin);
        var external = Token(HomeTenant, GaUpn, OtherOid, extra: new Claim(claimType, claimValue));

        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, external)).Allowed);
        Assert.False((await h.Middleware.DecideAsync("POST", "/api/auth/global-admins", null, external)).Allowed);
        VerifyNoPin(h);

        // The member the name was granted to pins with its first token, and the external account stays out.
        Assert.True((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, Token(HomeTenant, GaUpn, Oid))).Allowed);
        h.Repo.Verify(r => r.TryPinOnSignInAsync(GaUpn, HomeTenant, Oid, FreshIat.UtcDateTime), Times.Once);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null, external)).Allowed);
    }

    [Fact]
    public async Task UnpinnedDelegation_AGuestOfTheBoundTenant_ReachesNoManagedTenant()
    {
        var h = Build(Bound(MspUpn, HomeTenant, objectId: ""), delegatedTenant: ManagedTenant);
        var guest = Token(HomeTenant, MspUpn, OtherOid, extra: new Claim("acct", "1"));

        Assert.False((await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, guest)).Allowed);
        VerifyNoPin(h);
        Assert.True((await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, Token(HomeTenant, MspUpn, Oid))).Allowed);
    }

    [Fact]
    public async Task ABindingPinnedToAGuestsObjectId_AdmitsTheGuest()
    {
        // An operator who states tenant id and object id binds exactly that account, whatever kind it is.
        var h = Build(Bound(GaUpn, HomeTenant, Oid), globalRole: Constants.GlobalRoles.GlobalAdmin);

        Assert.True((await h.Middleware.DecideAsync("GET", "/api/global/raw/tables", null,
            Token(HomeTenant, GaUpn, Oid, extra: new Claim("acct", "1")))).Allowed);
    }

    // ── Delegated (MSP) tier ──────────────────────────────────────────────────────

    [Fact]
    public async Task BoundDelegatedAdmin_FromHomeTenant_IsRescuedOnManagedTenantRead()
    {
        var h = Build(Bound(MspUpn, HomeTenant), delegatedTenant: ManagedTenant);
        var r = await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, Token(HomeTenant, MspUpn));
        Assert.True(r.Allowed);
        Assert.True(r.Context!.IsDelegatedReader);
    }

    [Fact]
    public async Task ForeignTenantToken_WithDelegatedUpn_ResolvesEmptyScope()
    {
        // The finding's MSP variant: an attacker tenant (Pro via self-service trial) mints the delegated UPN.
        var h = Build(Bound(MspUpn, HomeTenant), delegatedTenant: ManagedTenant);
        var r = await h.Middleware.DecideAsync("GET", $"/api/config/{ManagedTenant}", null, Token(AttackerTenant, MspUpn));
        Assert.False(r.Allowed);
        Assert.False((await h.Middleware.DecideAsync("GET", "/api/config/all", null, Token(AttackerTenant, MspUpn))).Allowed);
    }

    [Fact]
    public async Task DelegatedService_ChecksBindingBeforeEntitlementGate()
    {
        var repo = new Mock<IAdminRepository>();
        repo.Setup(r => r.GetDelegatedTenantsAsync(It.IsAny<string>())).ReturnsAsync(new List<DelegatedAdminEntry>
        {
            new()
            {
                Upn = MspUpn, TenantId = ManagedTenant, Role = Constants.DelegatedRoles.DelegatedReader,
                IsEnabled = true, Status = Constants.DelegatedStatus.Active, Source = Constants.DelegatedSource.OperatorGranted,
            },
        });
        repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(It.IsAny<string>())).ReturnsAsync(new List<TenantGroupAssignment>());
        var editionLookups = 0;
        var svc = new DelegatedAdminService(
            repo.Object,
            new StubAdminIdentityBindingService(bound: false),
            new StubTenantEntitlementService(_ => { editionLookups++; return TenantEdition.Pro; }),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<DelegatedAdminService>.Instance);

        var scope = await svc.GetScopeAsync(new AdminIdentity(MspUpn, AttackerTenant, Oid));

        Assert.True(scope.IsEmpty);
        Assert.Equal(0, editionLookups);
    }
}
