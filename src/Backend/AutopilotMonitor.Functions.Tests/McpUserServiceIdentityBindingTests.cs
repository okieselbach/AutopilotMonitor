using System.Globalization;
using System.Net;
using System.Security.Claims;
using AutopilotMonitor.Functions.Functions.Infrastructure;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The McpUsers whitelist is keyed on a mutable, globally non-unique UPN string while the API accepts
/// tokens from every Entra tenant. A whitelist row (its grant, its usage-plan override AND its Disabled
/// kill-switch) must therefore be honoured only for the identity the UPN is bound to (tid + oid via
/// AdminIdentityBindings) — a foreign-tenant or recycled-UPN token carrying the same UPN sees no row.
/// </summary>
public class McpUserServiceIdentityBindingTests
{
    private const string Upn = "user@customer.example";
    private const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    private const string ForeignTenant = "22222222-2222-2222-2222-222222222222";
    private const string Oid = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";
    private const string OtherOid = "bbbbbbbb-2222-2222-2222-bbbbbbbbbbbb";

    private static readonly AdminIdentity Bound = AdminIdentity.Create(Upn, HomeTenant, Oid)!;

    private readonly Mock<IAdminRepository> _adminRepo = new();
    private readonly StubAdminIdentityBindingService _bindings;
    // Home-tenant membership for the AllMembers path: this suite is about the identity binding, so every
    // caller counts as a tenant member and only the binding decides (see McpUserServiceAllMembersTests).
    private readonly StubTenantMemberRoleResolver _memberRoles = StubTenantMemberRoleResolver.Everyone();
    private readonly McpUserService _sut;

    public McpUserServiceIdentityBindingTests()
    {
        // Binding verdict = "is this exactly the bound identity?" — the real service's semantics for a row
        // bound to (HomeTenant, Oid).
        _bindings = new StubAdminIdentityBindingService(id =>
            id != null
            && string.Equals(id.Upn, Upn, StringComparison.OrdinalIgnoreCase)
            && string.Equals(id.TenantId, HomeTenant, StringComparison.OrdinalIgnoreCase)
            && string.Equals(id.ObjectId, Oid, StringComparison.OrdinalIgnoreCase));
        _sut = Sut(_bindings, McpAccessPolicy.WhitelistOnly);
    }

    /// <summary>The service under <paramref name="policy"/>, with no platform role and no delegated scope for anyone.</summary>
    private McpUserService Sut(AdminIdentityBindingService bindings, McpAccessPolicy policy)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var globalAdmin = new Mock<GlobalAdminService>(
            _adminRepo.Object, bindings, cache, NullLogger<GlobalAdminService>.Instance) { CallBase = false };
        globalAdmin.Setup(x => x.GetGlobalRoleAsync(It.IsAny<AdminIdentity?>())).ReturnsAsync((string?)null);
        var delegatedAdmin = new Mock<DelegatedAdminService>(
            _adminRepo.Object, bindings, new StubTenantEntitlementService(TenantEdition.Pro),
            cache, NullLogger<DelegatedAdminService>.Instance) { CallBase = false };
        delegatedAdmin.Setup(x => x.GetScopeAsync(It.IsAny<AdminIdentity?>())).ReturnsAsync(DelegatedScope.Empty);
        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, cache) { CallBase = false };
        adminConfig.Setup(x => x.GetConfigurationAsync())
            .ReturnsAsync(new AdminConfiguration { McpAccessPolicy = policy.ToString() });
        return new McpUserService(_adminRepo.Object, bindings, cache, NullLogger<McpUserService>.Instance,
            globalAdmin.Object, delegatedAdmin.Object, adminConfig.Object, _memberRoles,
            new TenantConfigurationService(Mock.Of<IConfigRepository>(), NullLogger<TenantConfigurationService>.Instance, cache));
    }

    private void SetRow(bool enabled, string? plan = "pro") =>
        _adminRepo.Setup(x => x.GetMcpUserAsync(Upn))
            .ReturnsAsync(new McpUserEntry { Upn = Upn, IsEnabled = enabled, UsagePlan = plan });

    [Fact]
    public async Task Removing_the_whitelist_row_lets_the_binding_go_when_it_held_the_last_role()
    {
        // D-458: the binding service deletes the binding only if no cross-tenant row of the UPN is left.
        _adminRepo.Setup(x => x.RemoveMcpUserAsync(Upn)).ReturnsAsync(true);
        Assert.True(await _sut.RemoveMcpUserAsync(Upn));
        Assert.Equal(new[] { Upn }, _bindings.Released);

        _adminRepo.Setup(x => x.RemoveMcpUserAsync(Upn)).ReturnsAsync(false);
        Assert.False(await _sut.RemoveMcpUserAsync(Upn));
        Assert.Single(_bindings.Released);
    }

    // ── grant ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task BoundIdentity_WithEnabledRow_IsGranted()
    {
        SetRow(enabled: true);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.True(result.IsAllowed);
        Assert.Equal("McpUser", result.AccessGrant);
    }

    [Fact]
    public async Task ForeignTenantToken_WithSameUpn_IsDenied()
    {
        // The nOAuth-class premise: a token from an attacker-controlled tenant whose UPN claim renders as the
        // whitelisted string. Genuine token, only tid differs — must not inherit the row.
        SetRow(enabled: true);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, ForeignTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.Contains("not on the MCP whitelist", result.Reason);
        Assert.Equal(Constants.McpAccessDenials.NotWhitelisted, result.DenialCode);
    }

    [Fact]
    public async Task RecycledUpn_SameTenantDifferentOid_IsDenied()
    {
        SetRow(enabled: true);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, OtherOid));

        Assert.False(result.IsAllowed);
    }

    [Fact]
    public async Task IncompleteIdentity_NoTidOid_IsDenied()
    {
        SetRow(enabled: true);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, null, null));

        Assert.False(result.IsAllowed);
    }

    [Fact]
    public async Task NoRow_NeverConsultsBinding()
    {
        // Ordinary tenant users have no McpUsers row: one cached row read, no binding verdict, no log line. (The
        // fresh-token check before it reads the cached binding and judges nothing, D-462.)
        var probed = false;
        var sut = Sut(new StubAdminIdentityBindingService(_ => { probed = true; return true; }), McpAccessPolicy.WhitelistOnly);
        _adminRepo.Setup(x => x.GetMcpUserAsync(It.IsAny<string>())).ReturnsAsync((McpUserEntry?)null);

        var result = await sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.False(probed);
    }

    // ── kill-switch ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task DisabledRow_DeniesTheBoundIdentity()
    {
        SetRow(enabled: false);

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.Contains("disabled on the MCP whitelist", result.Reason);
    }

    [Fact]
    public async Task DisabledRow_DoesNotFireForAForeignSameUpnIdentity_UnderAllMembers()
    {
        // The kill-switch belongs to the bound identity: an operator's per-account disable must not deny an
        // unrelated same-UPN identity in another tenant (whose access comes from its own tenant's policy).
        var sut = Sut(_bindings, McpAccessPolicy.AllMembers);
        SetRow(enabled: false);

        var bound = await sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));
        var foreign = await sut.IsAllowedAsync(TokenIdentity.Of(Upn, ForeignTenant, Oid));

        Assert.False(bound.IsAllowed);
        Assert.True(foreign.IsAllowed);
        Assert.Equal("AllMembers", foreign.AccessGrant);
    }

    // ── a binding that waits for a newer token (D-462) ──────────────────────────

    [Fact]
    public async Task ATokenTheBindingPredates_AsksForAFreshToken_BeforeAnyGrantPath()
    {
        SetRow(enabled: true);
        _bindings.AwaitsFreshTokenFor = id => id != null && id.ObjectId == Oid;

        var result = await _sut.IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(result.IsAllowed);
        Assert.True(result.NeedsFreshToken);
        Assert.Equal(McpAccessCheckResult.FreshTokenReason, result.Reason);
        _adminRepo.Verify(x => x.GetMcpUserAsync(It.IsAny<string>()), Times.Never);
        Assert.Empty(_memberRoles.Lookups);
    }

    [Fact]
    public async Task ARebindTheCachedBindingMissed_AsksForANewToken_AndGrantsNothing()
    {
        // The cached binding says the token is newer than its last write; the stored row was rebound since. The pin judges
        // the stored row and refuses, and the front door answers with the pin's verdict: a 401 the MCP client renews its
        // token on, never a 403 it would keep for its token's lifetime.
        var written = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        _adminRepo.Setup(x => x.GetIdentityBindingAsync(Upn))
            .ReturnsAsync(new AdminIdentityBinding { Upn = Upn, TenantId = HomeTenant, ObjectId = "", WrittenAt = written });
        _adminRepo.Setup(x => x.TryPinOnSignInAsync(Upn, HomeTenant, Oid, It.IsAny<DateTime>()))
            .ReturnsAsync(new AdminIdentityBinding { Upn = Upn, TenantId = HomeTenant, ObjectId = "", WrittenAt = written.AddHours(1) });
        var bindings = new AdminIdentityBindingService(_adminRepo.Object, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<AdminIdentityBindingService>.Instance);
        var caller = TokenIdentity.Of(Upn, HomeTenant, Oid, issuedAtUtc: written.UtcDateTime.AddMinutes(10));
        SetRow(enabled: true);

        var result = await Sut(bindings, McpAccessPolicy.WhitelistOnly).IsAllowedAsync(caller);

        Assert.False(result.IsAllowed);
        Assert.True(result.NeedsFreshToken);
    }

    [Fact]
    public async Task ARebindBetweenTheFrontDoorAndTheWhitelistCheck_GrantsNothing_ButTheKillSwitchHolds()
    {
        // The front door saw the binding before the rebind, the whitelist check after it: the row's grant does not count
        // for this token, its kill switch does.
        var checks = 0;
        _bindings.AwaitsFreshTokenFor = _ => checks++ > 0;
        SetRow(enabled: false);
        var disabled = await Sut(_bindings, McpAccessPolicy.AllMembers).IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));
        checks = 0;
        SetRow(enabled: true);
        var enabled = await Sut(_bindings, McpAccessPolicy.WhitelistOnly).IsAllowedAsync(TokenIdentity.Of(Upn, HomeTenant, Oid));

        Assert.False(disabled.IsAllowed);
        Assert.False(disabled.NeedsFreshToken);
        Assert.Contains("disabled on the MCP whitelist", disabled.Reason);
        Assert.False(enabled.IsAllowed);
        Assert.Contains("not on the MCP whitelist", enabled.Reason);
    }

    [Fact]
    public async Task CheckMcpAccess_WithATokenTheBindingPredates_Answers401_SoTheClientRenewsItsToken()
    {
        // The MCP server answers a 401 of auth/mcp with invalid_token and the client fetches a new token; a 403 it would
        // cache and keep until the token expires.
        SetRow(enabled: true);
        _bindings.AwaitsFreshTokenFor = id => id != null && id.ObjectId == Oid;
        var (req, ctx) = EndpointHarness.Request(HomeTenant);
        ctx.Items["ClaimsPrincipal"] = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("tid", HomeTenant), new Claim("upn", Upn), new Claim("oid", Oid),
            new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
        }, "TestAuth"));

        var response = await Function().CheckMcpAccess(req, ctx);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.FreshTokenRequired, EndpointHarness.ErrorCode(response));
    }

    // ── usage-plan override ──────────────────────────────────────────────────────

    [Fact]
    public async Task GetBoundMcpUser_ReturnsRowOnlyForTheBoundIdentity()
    {
        SetRow(enabled: true, plan: "pro");

        Assert.NotNull(await _sut.GetBoundMcpUserAsync(Bound));
        Assert.Null(await _sut.GetBoundMcpUserAsync(AdminIdentity.Create(Upn, ForeignTenant, Oid)));
        Assert.Null(await _sut.GetBoundMcpUserAsync(AdminIdentity.Create(Upn, HomeTenant, OtherOid)));
        Assert.Null(await _sut.GetBoundMcpUserAsync(null));
    }

    // ── grant-time binding ───────────────────────────────────────────────────────

    [Fact]
    public async Task AddMcpUser_BindsTheUpnBeforeWritingTheRow()
    {
        var calls = new List<string>();
        _bindings.OnEnsureBound = () => calls.Add("bind");
        _adminRepo.Setup(x => x.AddMcpUserAsync(Upn, "ga@vendor.example"))
            .Callback(() => calls.Add("row")).ReturnsAsync(true);

        await _sut.AddMcpUserAsync(Upn, "GA@vendor.example", HomeTenant, Oid);

        Assert.Equal(new[] { "bind", "row" }, calls);
        Assert.Single(_bindings.Bindings);
        Assert.Equal((Upn, HomeTenant, Oid), _bindings.Bindings[0]);
    }

    [Fact]
    public async Task AddMcpUser_BindingConflict_WritesNoRow()
    {
        _bindings.OnEnsureBound = () => throw new IdentityBindingConflictException("already bound elsewhere");

        await Assert.ThrowsAsync<IdentityBindingConflictException>(
            () => _sut.AddMcpUserAsync(Upn, "ga@vendor.example", ForeignTenant, null));

        _adminRepo.Verify(x => x.AddMcpUserAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
    // ── POST global/mcp-users: the typed UPN is checked before anything is bound or written (D-461) ──

    /// <summary>What Microsoft Entra answers for a name's domain: the test UPN's domain belongs to its home tenant.</summary>
    private readonly StubEntraDomainOwnerLookup _entra = new StubEntraDomainOwnerLookup().Owns("customer.example", HomeTenant);

    private McpUserFunction Function() => new(
        NullLogger<McpUserFunction>.Instance, _sut, _entra.Resolver(),
        Mock.Of<IMetricsRepository>(), new Mock<OpsEventService>(null!, null!, null!) { CallBase = false }.Object,
        new MemoryCache(new MemoryCacheOptions()));

    /// <summary>A request of the signed-in Global Admin; the function names them as the one who added the row.</summary>
    private static (HttpRequestData Req, FunctionContext Ctx) OperatorRequest(object body)
        => EndpointHarness.Request(ForeignTenant, jsonBody: TestWire.Serialize(body), requestContext: new RequestContext
        {
            TenantId = ForeignTenant, TargetTenantId = ForeignTenant, UserPrincipalName = "ga@vendor.example",
        });

    [Theory]
    [InlineData("user@customer.example r")]
    [InlineData("app:11111111-1111-1111-1111-111111111111")]
    public async Task Adding_a_malformed_upn_is_400_and_binds_and_writes_nothing(string upn)
    {
        var (req, ctx) = OperatorRequest(new { upn, homeTenantId = HomeTenant });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_bindings.Bindings);
        _adminRepo.Verify(x => x.AddMcpUserAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Adding_a_pasted_upn_stores_it_trimmed_and_lower_cased()
    {
        var (req, ctx) = OperatorRequest(new { upn = " User@Customer.Example\t", homeTenantId = HomeTenant });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        _adminRepo.Verify(x => x.AddMcpUserAsync(Upn, It.IsAny<string>()), Times.Once);
    }

    // ── POST global/mcp-users: a person is bound in the tenant Microsoft Entra names for the name's domain ──

    [Fact]
    public async Task Adding_a_name_alone_binds_it_in_the_tenant_Entra_names_and_answers_with_it()
    {
        var (req, ctx) = OperatorRequest(new { upn = Upn });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HomeTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal((Upn, HomeTenant, (string?)null), Assert.Single(_bindings.Bindings));
    }

    [Theory]
    // Entra names another tenant than the stated one.
    [InlineData(Upn, ForeignTenant, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, HomeTenant)]
    // A typo in the domain: Entra knows no tenant for it.
    [InlineData("user@custmer.example", null, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, "knows no tenant")]
    [InlineData("user@custmer.example", HomeTenant, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, "knows no tenant")]
    // Entra does not answer.
    [InlineData("user@slow.example", null, HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError, "did not answer")]
    [InlineData("user@slow.example", HomeTenant, HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError, "did not answer")]
    public async Task Adding_a_name_Entra_does_not_confirm_is_refused_and_binds_and_writes_nothing(
        string upn, string? homeTenantId, HttpStatusCode status, string code, string reason)
    {
        _entra.Unanswered("slow.example");
        var (req, ctx) = OperatorRequest(new { upn, homeTenantId });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, EndpointHarness.ErrorCode(response));
        Assert.Contains(reason, EndpointHarness.Text(response, "error"));
        Assert.Empty(_bindings.Bindings);
        _adminRepo.Verify(x => x.AddMcpUserAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Adding_a_person_with_tenant_and_object_id_binds_that_account_without_asking_Entra()
    {
        var (req, ctx) = OperatorRequest(new { upn = Upn, homeTenantId = ForeignTenant, objectId = OtherOid });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(ForeignTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal((Upn, ForeignTenant, (string?)OtherOid), Assert.Single(_bindings.Bindings));
        Assert.Empty(_entra.Asked);
    }

    [Fact]
    public async Task Adding_an_application_binds_it_in_the_stated_tenant_without_asking_Entra()
    {
        const string applicationId = "cccccccc-3333-3333-3333-cccccccccccc";
        var (req, ctx) = OperatorRequest(new { applicationId, homeTenantId = ForeignTenant });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(ForeignTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal((Constants.PrincipalKeys.ForApplication(applicationId), ForeignTenant, (string?)null), Assert.Single(_bindings.Bindings));
        Assert.Empty(_entra.Asked);
    }

    [Fact]
    public async Task Adding_an_application_without_its_tenant_is_400_and_asks_nobody()
    {
        var (req, ctx) = OperatorRequest(new { applicationId = "cccccccc-3333-3333-3333-cccccccccccc" });

        var response = await Function().AddMcpUser(req, ctx);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_bindings.Bindings);
        Assert.Empty(_entra.Asked);
    }
}
