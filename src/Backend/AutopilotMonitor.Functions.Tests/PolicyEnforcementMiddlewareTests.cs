using System.Security.Claims;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Functions.Annotations;
using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Tests for <see cref="PolicyEnforcementMiddleware"/> via its transport-agnostic <c>DecideAsync</c> seam
/// (authorization + cross-tenant enforcement + RequestContext construction — everything <c>Invoke</c> does
/// minus reading the request / writing the response). Uses the REAL GlobalAdminService /
/// TenantAdminsService / TenantConfigurationService — they all resolve through <see cref="IAdminRepository"/>
/// + an in-memory cache, so only the repository is mocked.
///
/// Primary purpose: lock in the ADDITIVE GlobalReader semantics in the resolved RequestContext —
/// a UPN that is both a GlobalReader and its own tenant's Admin must still surface IsTenantAdmin=true
/// (otherwise admin SignalR group joins + admin-audience notifications regress), while a pure GlobalReader
/// stays read-only. Also covers the cross-tenant gate keying off HasGlobalScope.
/// </summary>
public partial class PolicyEnforcementMiddlewareTests
{
    private const string TenantA = "11111111-1111-1111-1111-111111111111";
    private const string TenantB = "22222222-2222-2222-2222-222222222222";
    /// <summary>The oid every <see cref="AuthedPrincipal"/> carries and the default identity binding pins.</summary>
    private const string TestOid = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";

    private sealed class Harness
    {
        public required PolicyEnforcementMiddleware Middleware { get; init; }
        public required Mock<IAdminRepository> Repo { get; init; }
        public required Mock<IConfigRepository> ConfigRepo { get; init; }

        public void AsGlobalRole(string role) =>
            Repo.Setup(r => r.GetGlobalRoleAsync(It.IsAny<string>())).ReturnsAsync(role);

        /// <summary>
        /// Re-homes the caller's identity binding (default: TenantA + <see cref="TestOid"/>). Cross-tenant roles
        /// resolve ONLY for a principal whose tid/oid match this — use it for principals minted in TenantB.
        /// </summary>
        public void BoundTo(string tenantId, string objectId = TestOid) =>
            Repo.Setup(r => r.GetIdentityBindingAsync(It.IsAny<string>()))
                .ReturnsAsync(new AdminIdentityBinding
                {
                    TenantId = tenantId.ToLowerInvariant(),
                    ObjectId = objectId.ToLowerInvariant(),
                });

        public void AsTenantAdmin(string tenantId, string upn) =>
            Repo.Setup(r => r.GetTenantMemberAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new TenantMember
                {
                    Upn = upn,
                    TenantId = tenantId,
                    Role = Constants.TenantRoles.Admin,
                    IsEnabled = true,
                });

        /// <summary>Grants the caller a delegated assignment over <paramref name="tenantId"/> at the given role.</summary>
        public void AsDelegated(string tenantId, string role = Constants.DelegatedRoles.DelegatedReader) =>
            Repo.Setup(r => r.GetDelegatedTenantsAsync(It.IsAny<string>()))
                .ReturnsAsync(new List<DelegatedAdminEntry>
                {
                    new()
                    {
                        TenantId = tenantId.ToLowerInvariant(),
                        Role = role,
                        IsEnabled = true,
                        Status = Constants.DelegatedStatus.Active,
                        Source = Constants.DelegatedSource.OperatorGranted,
                    },
                });
    }

    private static Harness BuildHarness()
    {
        var repo = new Mock<IAdminRepository>();
        repo.PinsMembersLikeStorage();
        // Defaults: no platform role, no tenant membership, no delegated assignments. Tests override per-case.
        repo.Setup(r => r.GetGlobalRoleAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        repo.Setup(r => r.GetTenantMemberAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((TenantMember?)null);
        repo.Setup(r => r.GetDelegatedTenantsAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<DelegatedAdminEntry>());
        // No group assignments by default (delegated scope resolves direct grants + group tenants).
        repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<TenantGroupAssignment>());
        // Every UPN is identity-bound to TenantA + TestOid by default (matches AuthedPrincipal(TenantA, …));
        // tests that mint the caller in TenantB re-home it via Harness.BoundTo.
        repo.Setup(r => r.GetIdentityBindingAsync(It.IsAny<string>()))
            .ReturnsAsync(new AdminIdentityBinding { TenantId = TenantA, ObjectId = TestOid });

        // Captured config repo: GetTenantConfigurationAsync returns null (tenant has no config row) so we can
        // assert that authorization role resolution never PERSISTS a default row as a side effect.
        var configRepo = new Mock<IConfigRepository>();
        configRepo.Setup(r => r.GetTenantConfigurationAsync(It.IsAny<string>()))
            .ReturnsAsync((TenantConfiguration?)null);

        var cache = new MemoryCache(new MemoryCacheOptions());
        // REAL binding service on the mocked repo: the middleware tests must exercise the identity check.
        var bindings = new AdminIdentityBindingService(repo.Object, cache, NullLogger<AdminIdentityBindingService>.Instance);
        var globalAdmin = new GlobalAdminService(repo.Object, bindings, cache, NullLogger<GlobalAdminService>.Instance);
        // Entitlements stubbed to Enterprise — the delegated-rescue tests here pin AUTHORIZATION
        // mechanics; the Enterprise-only edition gate is covered by DelegatedAdminEditionGateTests.
        var delegatedAdmin = new DelegatedAdminService(
            repo.Object,
            bindings,
            new StubTenantEntitlementService(AutopilotMonitor.Functions.Security.TenantEdition.Pro),
            cache,
            NullLogger<DelegatedAdminService>.Instance);
        var tenantAdmins = new TenantAdminsService(repo.Object, cache, NullLogger<TenantAdminsService>.Instance);
        var tenantConfig = new TenantConfigurationService(
            configRepo.Object, NullLogger<TenantConfigurationService>.Instance, cache);

        var mw = new PolicyEnforcementMiddleware(
            NullLogger<PolicyEnforcementMiddleware>.Instance, globalAdmin, delegatedAdmin, bindings,
            new TenantMemberRoleResolver(tenantAdmins, tenantConfig), tenantConfig,
            new RecordingDenialReporter());

        return new Harness { Middleware = mw, Repo = repo, ConfigRepo = configRepo };
    }

    // ── ASSUME-BREACH: which denials are reported as PrivilegedRouteDenied ──────────────────
    // The deny path in Invoke reports iff the decision denied a GlobalAdminOnly route with 403 by an
    // authenticated caller. DecideAsync is the seam: it must surface the denied tier on the result.

    [Fact]
    public async Task GlobalAdminOnly_denial_of_tenant_user_carries_the_policy_and_is_privileged()
    {
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, "admin@contoso.com");

        var r = await h.Middleware.DecideAsync("POST", "/api/global/raw/logs", null, AuthedPrincipal(TenantA, "admin@contoso.com"));

        Assert.False(r.Allowed);
        Assert.Equal(403, r.StatusCode);
        Assert.Equal(EndpointPolicy.GlobalAdminOnly, r.Policy);
        Assert.Equal("NotGlobalAdmin", r.LogReason);
        Assert.True(PolicyEnforcementMiddleware.IsPrivilegedDenial(r));
    }

    [Fact]
    public async Task GlobalReader_on_raw_table_is_denied_and_privileged()
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/tables/TenantConfiguration", null, AuthedPrincipal(TenantA, "reader@contoso.com"));

        Assert.False(r.Allowed);
        Assert.Equal(403, r.StatusCode);
        Assert.Equal(EndpointPolicy.GlobalAdminOnly, r.Policy);
        Assert.True(PolicyEnforcementMiddleware.IsPrivilegedDenial(r));
    }

    [Fact]
    public async Task GlobalAdmin_on_access_probe_is_allowed_and_not_privileged()
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/access-probe", null, AuthedPrincipal(TenantA, "ga@contoso.com"));

        Assert.True(r.Allowed);
        Assert.True(r.Context!.IsGlobalAdmin);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(r));
    }

    [Fact]
    public async Task Anonymous_on_GlobalAdminOnly_route_is_401_not_a_privileged_denial()
    {
        var h = BuildHarness();

        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/access-probe", null, principal: null);

        Assert.False(r.Allowed);
        Assert.Equal(401, r.StatusCode);
        Assert.Equal(EndpointPolicy.GlobalAdminOnly, r.Policy);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(r));
    }

    [Fact]
    public async Task Unregistered_route_has_no_policy_and_is_not_privileged()
    {
        var h = BuildHarness();

        var r = await h.Middleware.DecideAsync("GET", "/api/global/raw/does-not-exist", null, AuthedPrincipal(TenantA, "x@contoso.com"));

        Assert.False(r.Allowed);
        Assert.Null(r.Policy);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(r));
    }

    [Fact]
    public async Task Member_route_denial_is_not_privileged()
    {
        var h = BuildHarness();
        // No membership anywhere → MemberRead route denies with 403, but it is not the GA-only surface.
        var r = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantA}", null, AuthedPrincipal(TenantA, "nobody@contoso.com"));

        Assert.False(r.Allowed);
        Assert.NotEqual(EndpointPolicy.GlobalAdminOnly, r.Policy);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(r));
    }

    [Fact]
    public async Task BuildPrivilegedDenial_projects_claims_headers_role_and_correlation()
    {
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, "admin@contoso.com");
        var principal = AuthedPrincipal(TenantA, "admin@contoso.com");
        var r = await h.Middleware.DecideAsync("POST", "/api/global/raw/logs", null, principal);

        var d = PolicyEnforcementMiddleware.BuildPrivilegedDenial(
            r, "POST", "/api/global/raw/logs", principal, globalRole: null,
            clientSource: "mcp", mcpToolName: "query_backend_logs", correlationId: "corr-42");

        Assert.Equal("POST", d.Method);
        Assert.Equal("/api/global/raw/logs", d.Path);
        Assert.Equal(403, d.StatusCode);
        Assert.Equal("NotGlobalAdmin", d.Reason);
        Assert.Equal("GlobalAdminOnly", d.Policy);
        Assert.Equal("admin@contoso.com", d.Upn);
        Assert.Equal(TestOid, d.ObjectId);
        Assert.Equal(TenantA, d.TenantId);
        Assert.Equal("None", d.CallerRole);
        Assert.Equal("mcp", d.ClientSource);
        Assert.Equal("query_backend_logs", d.McpToolName);
        Assert.Equal("corr-42", d.CorrelationId);
        Assert.False(string.IsNullOrEmpty(d.CallerId));

        var reader = PolicyEnforcementMiddleware.BuildPrivilegedDenial(
            r, "POST", "/api/global/raw/logs", principal, globalRole: Constants.GlobalRoles.GlobalReader,
            clientSource: null, mcpToolName: null, correlationId: "");
        Assert.Equal(Constants.GlobalRoles.GlobalReader, reader.CallerRole);
        Assert.Null(reader.ClientSource);
        Assert.Null(reader.CorrelationId);
    }

    [Fact]
    public async Task BuildPrivilegedDenial_strips_control_characters_from_method_and_decoded_path()
    {
        var h = BuildHarness();
        var principal = AuthedPrincipal(TenantA, "admin@contoso.com");
        var r = await h.Middleware.DecideAsync("POST", "/api/global/raw/logs", null, principal);

        // A percent-decoded path or a hand-crafted method can carry CR/LF; the record feeds log lines,
        // the ops-events table and alert channels, so the barrier sits in the projection.
        var d = PolicyEnforcementMiddleware.BuildPrivilegedDenial(
            r, "PO\r\nST", "/api/global/raw/logs\r\nforged: line" + new string('x', 400), principal, globalRole: null,
            clientSource: null, mcpToolName: null, correlationId: null);

        Assert.Equal("POST", d.Method);
        Assert.DoesNotContain('\n', d.Path);
        Assert.DoesNotContain('\r', d.Path);
        Assert.StartsWith("/api/global/raw/logsforged: line", d.Path);
        Assert.Equal(256, d.Path.Length);
    }

    private static ClaimsPrincipal AuthedPrincipal(string tenantId, string upn, string objectId = TestOid)
        => new(new ClaimsIdentity(new[] { new Claim("tid", tenantId), new Claim("upn", upn), new Claim("oid", objectId) }, "TestAuth"));

    // ── A grant written on another instance counts on the next request ──────────────

    /// <summary>
    /// A new tenant's first admin opens the dashboard on an instance that resolved "no row" for them seconds
    /// earlier, while the auto-approve worker wrote their promotion out of reach of this process's cache
    /// invalidation. The session list must already admit them.
    /// </summary>
    [Fact]
    public async Task MemberRead_RowWrittenAfterADenial_IsAdmittedOnTheNextRequest()
    {
        const string upn = "first.admin@contoso.com";
        var h = BuildHarness();

        var before = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));
        h.AsTenantAdmin(TenantA, upn);
        var after = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.False(before.Allowed);
        Assert.True(after.Allowed);
        Assert.True(after.Context!.IsTenantAdmin);
    }

    // ── ADDITIVE: GlobalReader + own-tenant Admin keeps IsTenantAdmin ──────────────

    [Fact]
    public async Task MemberRead_GlobalReaderWhoIsAlsoTenantAdmin_KeepsIsTenantAdmin()
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        h.AsTenantAdmin(TenantA, upn);

        // /api/notifications is MemberRead — its audience depends on IsTenantAdmin.
        var result = await h.Middleware.DecideAsync("GET", "/api/notifications", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsGlobalReader);
        Assert.False(rc.IsGlobalAdmin);
        Assert.True(rc.IsTenantAdmin); // additive: own-tenant admin survives the global-role branch
        Assert.True(rc.HasGlobalScope);
    }

    [Fact]
    public async Task AuthenticatedUserWithRole_GlobalReaderWhoIsAlsoTenantAdmin_KeepsIsTenantAdmin()
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        h.AsTenantAdmin(TenantA, upn);

        // SignalR group join is AuthenticatedUserWithRole — the admin notification group gates on IsTenantAdmin.
        var result = await h.Middleware.DecideAsync("POST", "/api/realtime/groups/join", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalReader);
        Assert.True(result.Context!.IsTenantAdmin);
    }

    // ── Pure roles (regression guards for the TenantRole ?? UserRole fallback) ─────

    [Fact]
    public async Task MemberRead_PureGlobalReader_IsNotTenantAdmin()
    {
        const string upn = "reader@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        // No tenant membership (default null).

        var result = await h.Middleware.DecideAsync("GET", "/api/notifications", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalReader);
        Assert.False(result.Context!.IsTenantAdmin); // no own-tenant role ⇒ not a tenant admin
    }

    [Fact]
    public async Task MemberRead_PureTenantAdmin_IsTenantAdmin_NoGlobalScope()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn); // enabled Admin row, no global role

        var result = await h.Middleware.DecideAsync("GET", "/api/notifications", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsTenantAdmin);   // via the TenantRole ?? UserRole fallback (UserRole = "Admin")
        Assert.False(result.Context!.IsGlobalReader);
        Assert.False(result.Context!.IsGlobalAdmin);
    }

    // ── ADDITIVE write: GlobalReader + own-tenant Admin may still write own tenant ─

    [Fact]
    public async Task WriteRoute_GlobalReaderWhoIsAlsoTenantAdmin_AllowedInOwnTenant()
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        h.AsTenantAdmin(TenantA, upn);

        // PUT config/{tenantId} is TenantAdminOrGA (write). Route tenant == JWT tenant ⇒ own-tenant write.
        var result = await h.Middleware.DecideAsync("PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed); // additive: the tenant-admin hat still grants write in the own tenant
    }

    // ── Pure GlobalReader is read-only: write routes are denied ────────────────────

    [Fact]
    public async Task WriteRoute_PureGlobalReader_IsForbidden()
    {
        const string upn = "reader@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        // No tenant membership ⇒ no write path.

        var result = await h.Middleware.DecideAsync("PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    // ── ADDITIVE on every tier that decides inside a tenant: a platform role keeps the own-tenant role ──

    /// <summary>
    /// One route per tier that decides inside a tenant. Functions behind these tiers read
    /// RequestContext.IsTenantAdmin as the caller's own-tenant role; a tier that admits its platform-role
    /// branch without that role makes a write route refuse what the read route of the same resource offered.
    /// </summary>
    public static TheoryData<EndpointPolicy, string, string> TenantScopedTierRoutes => new()
    {
        { EndpointPolicy.AuthenticatedUserWithRole, "POST", "/api/realtime/groups/join" },
        { EndpointPolicy.MemberRead, "GET", "/api/notifications" },
        { EndpointPolicy.TenantAdminOrGlobalReader, "GET", $"/api/tenants/{TenantA}/graph-permissions/status" },
        { EndpointPolicy.TenantAdminOrOperator, "PUT", $"/api/sessions/{SessionA}/annotations/tenantadmin" },
        { EndpointPolicy.TenantAdminOrGA, "PATCH", $"/api/config/{TenantA}/fields" },
        { EndpointPolicy.BootstrapManagerOrGA, "POST", "/api/bootstrap/sessions" },
    };

    [Theory]
    [MemberData(nameof(TenantScopedTierRoutes))]
    public async Task TenantScopedTier_GlobalAdminWhoIsAlsoTenantAdmin_KeepsIsTenantAdmin(
        EndpointPolicy tier, string method, string path)
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        h.AsTenantAdmin(TenantA, upn);

        var result = await h.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantA, upn));

        Assert.Equal(tier, EndpointAccessPolicyCatalog.FindPolicy(method, path)!.Policy); // the sample is still on its tier
        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalAdmin);
        Assert.True(result.Context!.IsTenantAdmin);
    }

    [Theory]
    [MemberData(nameof(TenantScopedTierRoutes))]
    public async Task TenantScopedTier_GlobalAdminWithoutTenantRole_IsNotTenantAdmin(
        EndpointPolicy tier, string method, string path)
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        // No tenant membership (default null).

        var result = await h.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantA, "ga@platform.com"));

        Assert.Equal(tier, EndpointAccessPolicyCatalog.FindPolicy(method, path)!.Policy);
        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalAdmin);
        Assert.False(result.Context!.IsTenantAdmin);
    }

    /// <summary>A new tier fails here until it is placed: inside a tenant, and then in the theory above, or not.</summary>
    [Fact]
    public void EveryTier_IsPlacedInsideOrOutsideATenant()
    {
        var withoutTenant = new[]
        {
            EndpointPolicy.PublicAnonymous, EndpointPolicy.DeviceOrBootstrapAuth, EndpointPolicy.AuthenticatedUser,
            EndpointPolicy.GlobalReadOrAdmin, EndpointPolicy.GlobalReadOrDelegatedSubset, EndpointPolicy.GlobalAdminOnly,
        };
        var placed = TenantScopedTierRoutes.Select(row => (EndpointPolicy)row[0]).Concat(withoutTenant);

        Assert.Equal(Enum.GetValues<EndpointPolicy>().OrderBy(p => p), placed.OrderBy(p => p));
    }

    /// <summary>
    /// The portal offers an annotation lane for writing when the read route says so, and the write route
    /// decides again with the same matrix. Both routes must hand it the same roles for one caller.
    /// </summary>
    [Fact]
    public async Task Annotations_ReadAndWriteRoute_OfferAGlobalAdminTheSameLanesInTheOwnTenant()
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        h.AsTenantAdmin(TenantA, upn);
        var principal = AuthedPrincipal(TenantA, upn);

        var read = await h.Middleware.DecideAsync("GET", $"/api/sessions/{SessionA}/annotations", null, principal);
        var write = await h.Middleware.DecideAsync(
            "PUT", $"/api/sessions/{SessionA}/annotations/tenantadmin", null, principal);

        Assert.Equal(AnnotationLanes.All, WritableLanesInOwnTenant(read.Context!));
        Assert.Equal(AnnotationLanes.All, WritableLanesInOwnTenant(write.Context!));
    }

    private static string[] WritableLanesInOwnTenant(RequestContext ctx) => AnnotationLanes.All
        .Where(lane => UpsertSessionAnnotationFunction.IsLaneWritableByCaller(
            lane, ctx.UserRole, ctx.IsTenantAdmin, ctx.IsGlobalAdmin))
        .ToArray();

    // ── The member rule of the tiers that admit a Global Admin or an own-tenant member ──────────────

    [Theory]
    [InlineData(Constants.TenantRoles.Admin, true)]
    [InlineData(Constants.TenantRoles.Operator, false)]
    [InlineData(Constants.TenantRoles.Viewer, false)]
    public async Task TenantAdminOrGA_AdmitsOnlyTheAdminAmongMembers(string role, bool allowed)
    {
        const string upn = "member@contoso.com";
        var h = BuildHarness();
        AsTenantMemberRole(h, TenantA, upn, role);

        var result = await h.Middleware.DecideAsync(
            "PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantA, upn));

        Assert.Equal(allowed, result.Allowed);
        if (!allowed) Assert.Equal(403, result.StatusCode);
    }

    [Theory]
    [InlineData(Constants.TenantRoles.Admin, false, true)]
    [InlineData(Constants.TenantRoles.Operator, true, true)]
    [InlineData(Constants.TenantRoles.Operator, false, false)]
    [InlineData(Constants.TenantRoles.Viewer, true, false)]
    public async Task BootstrapManagerOrGA_AdmitsTheAdminAndTheOperatorWithThePermission(
        string role, bool canManageBootstrapTokens, bool allowed)
    {
        const string upn = "member@contoso.com";
        var h = BuildHarness();
        h.Repo.Setup(r => r.GetTenantMemberAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new TenantMember
            {
                Upn = upn,
                TenantId = TenantA,
                Role = role,
                IsEnabled = true,
                CanManageBootstrapTokens = canManageBootstrapTokens,
            });

        var result = await h.Middleware.DecideAsync(
            "POST", "/api/bootstrap/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.Equal(allowed, result.Allowed);
        if (!allowed) Assert.Equal(403, result.StatusCode);
    }

    // ── TenantAdminOrOperator (POST sessions/{id}/actions — "Collect Logs") ────────

    private const string SessionA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

    private static void AsTenantMemberRole(Harness h, string tenantId, string upn, string role) =>
        h.Repo.Setup(r => r.GetTenantMemberAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new TenantMember { Upn = upn, TenantId = tenantId, Role = role, IsEnabled = true });

    [Fact]
    public async Task SessionActions_TenantOperator_IsAllowed_WithOperatorRoleOnContext()
    {
        const string upn = "operator@contoso.com";
        var h = BuildHarness();
        AsTenantMemberRole(h, TenantA, upn, Constants.TenantRoles.Operator);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/sessions/{SessionA}/actions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        // The function's per-type gate depends on these exact flags: an Operator must arrive
        // with IsTenantAdmin=false + UserRole=Operator so terminate_session/rotate_config 403.
        Assert.False(result.Context!.IsTenantAdmin);
        Assert.Equal(Constants.TenantRoles.Operator, result.Context!.UserRole);
    }

    [Fact]
    public async Task SessionActions_TenantAdmin_IsAllowed_WithAdminFlag()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/sessions/{SessionA}/actions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsTenantAdmin);
    }

    [Fact]
    public async Task SessionActions_TenantViewer_IsForbidden()
    {
        const string upn = "viewer@contoso.com";
        var h = BuildHarness();
        AsTenantMemberRole(h, TenantA, upn, Constants.TenantRoles.Viewer);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/sessions/{SessionA}/actions", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task SessionActions_NonMember_IsForbidden()
    {
        var h = BuildHarness(); // defaults: no membership, no global role

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/sessions/{SessionA}/actions", null, AuthedPrincipal(TenantA, "outsider@contoso.com"));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task SessionActions_GlobalAdmin_IsAllowed()
    {
        const string upn = "ga@platform.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/sessions/{SessionA}/actions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalAdmin);
    }

    [Fact]
    public async Task SessionActions_PureGlobalReader_IsForbidden_WriteTier()
    {
        const string upn = "reader@platform.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/sessions/{SessionA}/actions", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    // ── config GET (MemberRead): own-tenant admin view vs redacted reader/member view ──
    // GetTenantConfigurationFunction redacts unless GA or own-tenant Admin (CanViewSecrets).
    // These lock in the RequestContext that drives that decision.

    [Fact]
    public async Task ConfigGet_GlobalReaderWhoIsOwnTenantAdmin_OwnTenant_IsFullView()
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        h.AsTenantAdmin(TenantA, upn);

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantA}", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsTenantAdmin);
        Assert.Equal(rc.TenantId, rc.TargetTenantId); // own tenant ⇒ ownTenantAdminView ⇒ FULL config (not redacted)
    }

    [Fact]
    public async Task ConfigGet_GlobalReaderCrossTenant_IsReaderView()
    {
        const string upn = "dual@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        h.AsTenantAdmin(TenantA, upn); // admin of their OWN tenant (A); role resolves against JWT tenant

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsGlobalReader);
        Assert.True(rc.IsTenantAdmin);                  // admin of A…
        Assert.NotEqual(rc.TenantId, rc.TargetTenantId); // …but viewing B ⇒ reader view ⇒ REDACTED
        Assert.Equal(TenantB, rc.TargetTenantId);
    }

    [Fact]
    public async Task ConfigGet_OwnTenantOperator_IsAllowed_RedactedMemberView()
    {
        // Read-only Settings view for troubleshooting staff: an own-tenant Operator is admitted
        // (MemberRead) but arrives with IsTenantAdmin=false, so CanViewSecrets ⇒ redacted copy.
        const string upn = "operator@contoso.com";
        var h = BuildHarness();
        AsTenantMemberRole(h, TenantA, upn, Constants.TenantRoles.Operator);

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantA}", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.False(rc.IsTenantAdmin);
        Assert.False(GetTenantConfigurationFunction.CanViewSecrets(rc));
    }

    [Fact]
    public async Task ConfigGet_CrossTenantOperator_IsForbidden()
    {
        // Membership is resolved against the caller's JWT tenant — an Operator of A naming
        // tenant B in the route is a cross-tenant read and must stay 403.
        const string upn = "operator@contoso.com";
        var h = BuildHarness();
        AsTenantMemberRole(h, TenantA, upn, Constants.TenantRoles.Operator);

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    // ── Cross-tenant read: GlobalReader crosses tenants (HasGlobalScope gate) ───────

    [Fact]
    public async Task CrossTenantRead_GlobalReader_AllowedAndTargetsForeignTenant()
    {
        const string upn = "reader@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        // Reader in TenantA reading TenantB's config (RouteParam). HasGlobalScope ⇒ cross-tenant allowed.
        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.Equal(TenantB, result.Context!.TargetTenantId);
    }

    [Fact]
    public async Task CrossTenantRead_PureTenantAdmin_IsForbidden()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn); // admin of A only, no global scope

        // Admin of TenantA trying to read TenantB's config → cross-tenant blocked.
        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal("CrossTenantAccessDenied", result.ErrorCode);
    }

    // ── Unauthenticated / unregistered ─────────────────────────────────────────────

    [Fact]
    public async Task MemberRead_NoPrincipal_IsUnauthorized()
    {
        var h = BuildHarness();
        var result = await h.Middleware.DecideAsync("GET", "/api/notifications", null, principal: null);

        Assert.False(result.Allowed);
        Assert.Equal(401, result.StatusCode);
    }

    [Fact]
    public async Task UnregisteredRoute_IsForbidden()
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var result = await h.Middleware.DecideAsync("GET", "/api/does-not-exist", null, AuthedPrincipal(TenantA, "ga@contoso.com"));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal("Forbidden", result.ErrorCode);
    }

    // ── Delegated admin ("scoped global" / MSP): reads a SUBSET of tenants ──────────
    // A delegated reader signs into their OWN home tenant (TenantA) but manages TenantB.

    [Fact]
    public async Task Delegated_CrossTenantRead_RouteParam_AllowedForAssignedTenant()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB); // delegated reader of B; NOT a member of A, no global role

        // GET config/{B} is TenantAdminOrGlobalReader + RouteParam — a delegated read tier.
        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.Equal(TenantB, rc.TargetTenantId);
        Assert.True(rc.IsDelegatedReader);
        Assert.True(rc.IsDelegated);
        Assert.True(rc.HasFleetScope);
        Assert.False(rc.IsGlobalReader);   // delegated is NOT platform scope
        Assert.False(rc.IsTenantAdmin);    // no own-tenant admin ⇒ config GET redacts secrets for them
        Assert.Contains(TenantB.ToLowerInvariant(), rc.AllowedTenantIds!);
    }

    [Fact]
    public async Task Delegated_CrossTenantRead_QueryParam_AllowedForAssignedTenant()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        // GET sessions/{id} is MemberRead + QueryParam — the function reads ?tenantId=.
        var result = await h.Middleware.DecideAsync(
            "GET", "/api/sessions/abc-123", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.Equal(TenantB, result.Context!.TargetTenantId);
        Assert.True(result.Context!.IsDelegatedReader);
    }

    [Fact]
    public async Task Delegated_SessionEvents_QueryParam_AllowedForAssignedTenant()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        // The core MSP drill-in read: a managed tenant's session event timeline.
        // GET sessions/{id}/events is MemberRead + QueryParam — reachable via the delegated scope.
        var result = await h.Middleware.DecideAsync(
            "GET", "/api/sessions/abc-123/events", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.Equal(TenantB, result.Context!.TargetTenantId);
        Assert.True(result.Context!.IsDelegatedReader);
    }

    /// <summary>The caller is assigned to <paramref name="home"/>'s self-service group, which manages <paramref name="managed"/>.</summary>
    private static void AsSelfServiceAssignee(Harness h, string home, string managed)
    {
        var groupId = Constants.TenantGroupIds.ForHomeTenant(home);
        h.Repo.Setup(r => r.GetGroupAssignmentsForUpnAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<TenantGroupAssignment>
            {
                new() { GroupId = groupId, Role = Constants.DelegatedRoles.DelegatedReader, IsEnabled = true },
            });
        h.Repo.Setup(r => r.GetGroupMembershipAsync(groupId))
            .ReturnsAsync(new TenantGroupMembership { GroupId = groupId, TenantIds = new List<string> { managed } });
    }

    [Fact]
    public async Task Delegated_SelfServiceAssignee_RemovedFromTheManagingTenant_IsForbiddenOnTheManagedTenant()
    {
        // A member removed or disabled under Access Management may still hold the msp-{home} assignment row;
        // it no longer rescues them into the customers the managing tenant manages.
        const string upn = "leaver@partner.example";
        var h = BuildHarness();
        AsSelfServiceAssignee(h, home: TenantA, managed: TenantB); // harness default: no TenantAdmins row anywhere

        var result = await h.Middleware.DecideAsync(
            "GET", "/api/sessions/abc-123/events", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_SelfServiceAssignee_EnabledInTheManagingTenant_ReadsTheManagedTenant()
    {
        const string upn = "analyst@partner.example";
        var h = BuildHarness();
        AsSelfServiceAssignee(h, home: TenantA, managed: TenantB);
        h.Repo.Setup(r => r.GetTenantMemberAsync(TenantA, upn)).ReturnsAsync(new TenantMember
        {
            Upn = upn,
            TenantId = TenantA,
            Role = Constants.TenantRoles.Viewer,
            IsEnabled = true,
        });

        var result = await h.Middleware.DecideAsync(
            "GET", "/api/sessions/abc-123/events", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.Equal(TenantB, result.Context!.TargetTenantId);
        Assert.True(result.Context!.IsDelegatedReader);
    }

    [Fact]
    public async Task Delegated_SessionMutation_IsForbidden()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB); // read-only over B

        // A delegated reader must NOT mutate a managed tenant's session. POST sessions/{id}/mark-failed is
        // TenantAdminOrGA — not a delegated read tier — so the read-only drill-in stays read-only.
        var result = await h.Middleware.DecideAsync(
            "POST", "/api/sessions/abc-123/mark-failed", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_CrossTenantRead_UnassignedTenant_HitsCrossTenantGate()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);        // delegated to B only
        h.AsTenantAdmin(TenantA, upn); // admin of own tenant A ⇒ passes the read tier…

        // …but tries to cross into a THIRD tenant they were never assigned ⇒ blocked at the cross-tenant gate.
        const string tenantC = "33333333-3333-3333-3333-333333333333";
        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{tenantC}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal("CrossTenantAccessDenied", result.ErrorCode);
    }

    [Fact]
    public async Task Delegated_NonMember_UnassignedTenant_IsForbidden()
    {
        // A pure delegated admin of B (no own-tenant membership) hitting an unassigned tenant C is denied
        // at the policy tier (not a member, not global, not delegated of C) — still 403, just earlier.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        const string tenantC = "33333333-3333-3333-3333-333333333333";
        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{tenantC}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_WriteRoute_OnAssignedTenant_IsForbidden()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB, Constants.DelegatedRoles.DelegatedAdmin); // even a DelegatedAdmin row…

        // PUT config/{B} is TenantAdminOrGA (write). Phase 1: delegation never satisfies a write tier.
        var result = await h.Middleware.DecideAsync("PATCH", $"/api/config/{TenantB}/fields", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    // ── Tenant Groups management — GlobalAdminOnly mutations, GlobalReadOrAdmin list ──

    [Fact]
    public async Task TenantGroups_Mutation_PureDelegated_IsForbidden()
    {
        // A delegated ("MSP") admin must never manage groups — every mutation is GlobalAdminOnly,
        // which is not a read tier, so the delegated rescue cannot admit it.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB, Constants.DelegatedRoles.DelegatedAdmin);

        var result = await h.Middleware.DecideAsync(
            "POST", "/api/global/tenant-groups/tpl-1/assignees", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task TenantGroups_RemoveTenant_PureGlobalReader_IsForbidden()
    {
        // The one {tenantId} route (RouteParam) is still GlobalAdminOnly — a read-only Global Reader is denied.
        const string upn = "reader@vendor.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync(
            "DELETE", $"/api/global/tenant-groups/tpl-1/tenants/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task TenantGroups_List_GlobalReader_IsAllowed()
    {
        // Listing groups is GlobalReadOrAdmin — a read-only Global Reader may audit them.
        const string upn = "reader@vendor.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync(
            "GET", "/api/global/tenant-groups", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    [Fact]
    public async Task TenantGroups_Create_GlobalAdmin_IsAllowed()
    {
        const string upn = "ga@vendor.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var result = await h.Middleware.DecideAsync(
            "POST", "/api/global/tenant-groups", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    // ── Transactional config patch (TenantAdminOrGA) / backups + revert (GlobalAdminOnly) ──

    [Fact]
    public async Task ConfigFieldPatchRoutes_GlobalAdmin_IsAllowed()
    {
        const string upn = "ga@vendor.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        foreach (var (method, path) in new[]
        {
            ("PATCH", $"/api/config/{TenantB}/fields"),
            ("GET", $"/api/config/{TenantB}/backups"),
            ("POST", $"/api/config/{TenantB}/revert"),
        })
        {
            var result = await h.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantA, upn));
            Assert.True(result.Allowed, $"{method} {path} must admit a Global Admin");
        }
    }

    [Fact]
    public void ConfigFieldsSchema_LiteralRoute_WinsOverTenantIdTemplate()
    {
        // "fields-schema" must never be swallowed as a {tenantId} of the MemberRead config GET —
        // FindPolicy's literal-over-template precedence is what this feature's route relies on
        // (same mechanism as config/all).
        var entry = EndpointAccessPolicyCatalog.FindPolicy("GET", "/api/config/fields-schema");
        Assert.NotNull(entry);
        Assert.Equal("config/fields-schema", entry!.RouteTemplate);
        Assert.Equal(EndpointPolicy.GlobalAdminOnly, entry.Policy);
    }

    [Fact]
    public async Task ConfigFieldsSchema_GlobalAdminAllowed_ReaderAndTenantAdminForbidden()
    {
        var ga = BuildHarness();
        ga.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        Assert.True((await ga.Middleware.DecideAsync(
            "GET", "/api/config/fields-schema", null, AuthedPrincipal(TenantA, "ga@vendor.example"))).Allowed);

        var reader = BuildHarness();
        reader.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        Assert.False((await reader.Middleware.DecideAsync(
            "GET", "/api/config/fields-schema", null, AuthedPrincipal(TenantA, "reader@vendor.example"))).Allowed);

        var tenantAdmin = BuildHarness();
        tenantAdmin.AsTenantAdmin(TenantA, "admin@contoso.com");
        Assert.False((await tenantAdmin.Middleware.DecideAsync(
            "GET", "/api/config/fields-schema", null, AuthedPrincipal(TenantA, "admin@contoso.com"))).Allowed);
    }

    [Fact]
    public async Task ConfigBackupAndRevertRoutes_TenantAdmin_GlobalReader_Delegated_AreForbidden()
    {
        // Backups + revert stay deliberately GA-only (operator restore surface) — even the
        // tenant's OWN admin is denied. Only the PATCH line was widened in phase 2.
        foreach (var (method, path) in new[]
        {
            ("GET", $"/api/config/{TenantA}/backups"),
            ("POST", $"/api/config/{TenantA}/revert"),
        })
        {
            var ownAdmin = BuildHarness();
            ownAdmin.AsTenantAdmin(TenantA, "admin@contoso.com");
            var adminResult = await ownAdmin.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantA, "admin@contoso.com"));
            Assert.False(adminResult.Allowed, $"{method} {path} must deny a tenant admin");

            var reader = BuildHarness();
            reader.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
            reader.BoundTo(TenantB);
            var readerResult = await reader.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantB, "reader@vendor.example"));
            Assert.False(readerResult.Allowed, $"{method} {path} must deny a read-only Global Reader");

            var delegated = BuildHarness();
            delegated.AsDelegated(TenantA, Constants.DelegatedRoles.DelegatedAdmin);
            delegated.BoundTo(TenantB);
            var delegatedResult = await delegated.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantB, "msp@partner.example"));
            Assert.False(delegatedResult.Allowed, $"{method} {path} must deny a delegated (MSP) admin");
        }
    }

    [Fact]
    public async Task ConfigFieldPatch_OwnTenantAdmin_IsAllowed()
    {
        // Phase 2: the web's per-section save PATCHes the caller's own config row. The
        // GA-only field protection moved into the service's TenantAdmin caller tier
        // (explicit 400 per field) — the route itself admits the own-tenant admin.
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, "admin@contoso.com");

        var result = await h.Middleware.DecideAsync(
            "PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantA, "admin@contoso.com"));

        Assert.True(result.Allowed);
    }

    [Fact]
    public async Task ConfigFieldPatch_ForeignTenant_Reader_Delegated_AreForbidden()
    {
        // RouteParam scoping: a tenant admin cannot patch ANOTHER tenant's row; the read-only
        // Global Reader and delegated (MSP) admins stay excluded entirely.
        var foreignAdmin = BuildHarness();
        foreignAdmin.AsTenantAdmin(TenantA, "admin@contoso.com");
        var foreignResult = await foreignAdmin.Middleware.DecideAsync(
            "PATCH", $"/api/config/{TenantB}/fields", null, AuthedPrincipal(TenantA, "admin@contoso.com"));
        Assert.False(foreignResult.Allowed, "own-tenant admin must not patch a foreign tenant's config");

        var reader = BuildHarness();
        reader.AsGlobalRole(Constants.GlobalRoles.GlobalReader);
        reader.BoundTo(TenantB);
        var readerResult = await reader.Middleware.DecideAsync(
            "PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantB, "reader@vendor.example"));
        Assert.False(readerResult.Allowed, "read-only Global Reader must not patch config fields");

        var delegated = BuildHarness();
        delegated.AsDelegated(TenantA, Constants.DelegatedRoles.DelegatedAdmin);
        delegated.BoundTo(TenantB);
        var delegatedResult = await delegated.Middleware.DecideAsync(
            "PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantB, "msp@partner.example"));
        Assert.False(delegatedResult.Allowed, "delegated (MSP) admin must not patch config fields");
    }

    [Fact]
    public async Task Delegated_OwnHomeTenant_NonMember_IsStillForbidden()
    {
        // A delegated admin of B who is NOT a member of their own home tenant A must not gain read of A
        // just by being a delegated admin of something else.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        // GET config/{A} — A is their JWT tenant, but they have no membership there.
        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantA}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public void GlobalSessions_IsBoundedSubsetTier()
    {
        // global/sessions + global/stats/sessions are GlobalReadOrDelegatedSubset (bounded aggregate for
        // delegated) yet keep QueryParam scoping (single-tenant drill). config/all is the same tier sans drill.
        foreach (var path in new[] { "/api/global/sessions", "/api/global/stats/sessions" })
        {
            var entry = EndpointAccessPolicyCatalog.FindPolicy("GET", path);
            Assert.NotNull(entry);
            Assert.Equal(EndpointPolicy.GlobalReadOrDelegatedSubset, entry!.Policy);
            Assert.Equal(TenantScoping.QueryParam, entry.TenantScoping);
        }
    }

    [Fact]
    public async Task Delegated_GlobalSessions_NoTenantId_IsBoundedAggregate()
    {
        // global/sessions WITHOUT ?tenantId= is the BOUNDED aggregate for a delegated ("MSP") caller: the
        // subset tier admits them and publishes the managed set on AllowedTenantIds, which the handler uses
        // to restrict the cross-tenant fan-out to those tenants. (global/metrics/summary, still on the plain
        // GlobalReadOrAdmin tier, stays forbidden without a tenantId — see Delegated_MetricsSummary_* below.)
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsDelegatedReader);
        Assert.False(rc.IsGlobalReader);
        Assert.NotNull(rc.AllowedTenantIds);
        Assert.Contains(TenantB.ToLowerInvariant(), rc.AllowedTenantIds!);
    }

    [Fact]
    public async Task Delegated_GlobalSessions_WithTenantId_IsADrill()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/sessions", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsDelegatedReader);
        Assert.Equal(TenantB, rc.TargetTenantId);
    }

    [Fact]
    public async Task Delegated_ConfigAll_IsADirectoryListing_AdmittedAndBounded()
    {
        // Subset tier with TenantScoping.None: admitted + bounded, but no data fan-out.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/config/all", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsDelegatedReader);
        Assert.NotNull(rc.AllowedTenantIds);
    }

    [Fact]
    public async Task Delegated_Read_DoesNotCreateConfigForMspHomeTenant()
    {
        // Regression: authorization role resolution touches the caller's OWN home tenant role path before
        // the delegated rescue. That lookup must be side-effect-free — an external MSP user whose home
        // tenant (A) is not onboarded must NOT get a phantom TenantConfiguration row written on their first
        // cross-tenant read. (See ResolveEffectiveRoleAsync → TryGetConfigurationAsync, non-creating.)
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB); // delegated reader of B; home tenant A has no membership and no config row

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed); // the delegated read itself is allowed…
        // …but no config row was persisted for the MSP's home tenant A (nor any tenant).
        h.ConfigRepo.VerifyNoTenantConfigWrite();
    }

    // ── Phase 2a: delegated single-tenant access to cross-tenant /api/global/* read endpoints ──

    [Fact]
    public async Task Delegated_GlobalEndpoint_SingleTenant_InScope_IsAllowed()
    {
        // global/sessions?tenantId=B — SAFE route (handler restricts to the named tenant), B in scope.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/sessions", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.Equal(TenantB, rc.TargetTenantId);
        Assert.True(rc.IsDelegatedReader);
        Assert.False(rc.IsGlobalReader);
        Assert.Contains(TenantB.ToLowerInvariant(), rc.AllowedTenantIds!);
    }

    [Fact]
    public async Task Delegated_MetricsSummary_SingleTenant_InScope_IsAllowed()
    {
        // global/metrics/summary?tenantId=B — Phase 6 recatalog to QueryParam: the handler filters the
        // summary to the named tenant, so a delegated reader (get_metrics over MCP) reaches it for B.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/metrics/summary", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsDelegatedReader);
        Assert.Equal(TenantB, result.Context!.TargetTenantId);
    }

    [Fact]
    public async Task Delegated_MetricsSummary_Aggregate_NoTenantId_IsForbidden()
    {
        // Without ?tenantId= the delegated rescue resolves no target ⇒ the aggregate summary stays blocked.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/metrics/summary", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_GlobalEndpoint_SingleTenant_OutOfScope_IsForbidden()
    {
        // global/sessions?tenantId=C — C is not in the delegated set ⇒ blocked.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        const string tenantC = "33333333-3333-3333-3333-333333333333";
        var result = await h.Middleware.DecideAsync("GET", "/api/global/sessions", tenantC, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_GlobalSessions_HomeTenantDrill_AdmittedButNotInAllowedSet()
    {
        // global/sessions?tenantId=<the caller's OWN JWT tenant> — crossTenant is false, so the delegated
        // scoped-route check is skipped and the subset tier admits the caller. This is BY DESIGN (admit +
        // publish AllowedTenantIds, handler bounds): the home tenant is NOT in AllowedTenantIds, so the repo
        // (TableStorageService.DrillOutsideBound) returns empty. This test pins that contract so the bound is
        // never silently widened to include the unmanaged home tenant. Covered end-to-end by
        // DelegatedBoundedAggregateTests.BoundedDrill/Stats_UnmanagedTenant_*.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/sessions", TenantA, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsDelegatedReader);
        Assert.NotNull(rc.AllowedTenantIds);
        Assert.DoesNotContain(TenantA.ToLowerInvariant(), rc.AllowedTenantIds!);
        Assert.Contains(TenantB.ToLowerInvariant(), rc.AllowedTenantIds!);
    }

    [Fact]
    public async Task Delegated_AggregateOnlyRoute_WithTenantId_StaysBlocked()
    {
        // global/presence is AGGREGATE-ONLY: its handler ignores ?tenantId= and returns ALL tenants'
        // presence. It MUST stay TenantScoping.None so a delegated caller can never reach it — even if they
        // pass a tenantId in their scope. (If this ever flips to QueryParam it's a cross-tenant leak.)
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/presence", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_OpsEvents_WithManagedTenantId_IsForbidden()
    {
        // ops-events is platform-operational (GA/Reader-only BY INTENT), so it is TenantScoping.None — a
        // delegated ("MSP") admin must NOT reach it even with a tenantId in their managed set. Unlike the
        // aggregate-only routes above this is a DELIBERATE least-privilege choice (the handler COULD bound by
        // tenant), not a technical can't-bound limitation. If this ever flips to QueryParam, delegated regains it.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/ops-events", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task GlobalReader_OpsEvents_IsAllowed()
    {
        // The None scoping excludes only delegated — the read-only Global Reader (and GA) keep ops-events.
        const string upn = "reader@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/ops-events", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    /// <summary>
    /// Operator reads whose ?tenantId= is a handler-side filter for a Global Admin / Global Reader: session reports
    /// (GA-only AdminNote, submitter contact data), rule submissions (contact e-mail, reviewer, review comment), MCP
    /// usage (a tenant's organization budget by account, the all-tenant overview with every tenant's accounts and
    /// tools) and verdict calibration (classifier diagnostics, drift alerts). None of it is the managed tenant's
    /// telemetry, so a delegated (MSP) reader never reaches them.
    /// </summary>
    public static TheoryData<string> OperatorFilterReads => new()
    {
        "/api/global/session-reports",
        "/api/global/rule-submissions",
        "/api/global/metrics/mcp-usage/organization",
        "/api/global/metrics/mcp-usage/overview",
        "/api/global/metrics/verdict-calibration",
    };

    [Theory]
    [MemberData(nameof(OperatorFilterReads))]
    public async Task Delegated_OperatorFilterReads_WithManagedTenantId_AreForbidden(string path)
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", path, TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Theory]
    [MemberData(nameof(OperatorFilterReads))]
    public async Task GlobalReader_OperatorFilterReads_WithTenantFilter_StayAllowed(string path)
    {
        const string upn = "reader@vendor.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync("GET", path, TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalReader);
    }

    // ── Invoke adapter: the tenantId the middleware authorizes is the one the handler reads ──
    // Handlers read req.Query (HttpUtility.ParseQueryString), which comma-joins a repeated key. Deciding on the
    // first value alone let ?tenantId=B&tenantId=C pass the cross-tenant check on B while the handler read "B,C".

    private static async Task<(bool NextCalled, int StatusCode, RequestContext? Context)> InvokeAsync(
        Harness h, string path, string queryString, ClaimsPrincipal principal)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(queryString);
        http.Response.Body = new MemoryStream();
        var items = new Dictionary<object, object> { ["HttpRequestContext"] = http, ["ClaimsPrincipal"] = principal };
        var context = new Mock<FunctionContext>();
        context.SetupGet(c => c.Items).Returns(items);

        var nextCalled = false;
        await h.Middleware.Invoke(context.Object, _ => { nextCalled = true; return Task.CompletedTask; });
        items.TryGetValue(RequestContext.ItemsKey, out var resolved);
        return (nextCalled, http.Response.StatusCode, resolved as RequestContext);
    }

    [Fact]
    public async Task Invoke_RepeatedTenantId_DelegatedReader_IsForbidden()
    {
        // B is managed, C is not — the handler would read "B,C", so the decision is taken on "B,C".
        const string tenantC = "33333333-3333-3333-3333-333333333333";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var run = await InvokeAsync(h, "/api/global/metrics/fleet-health", $"?tenantId={TenantB}&tenantId={tenantC}",
            AuthedPrincipal(TenantA, "msp@partner.example"));

        Assert.False(run.NextCalled);
        Assert.Equal(403, run.StatusCode);
    }

    [Fact]
    public async Task Invoke_ManagedTenantId_DelegatedReader_IsAdmitted()
    {
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var run = await InvokeAsync(h, "/api/global/metrics/fleet-health", $"?tenantId={TenantB}",
            AuthedPrincipal(TenantA, "msp@partner.example"));

        Assert.True(run.NextCalled);
        Assert.True(run.Context!.IsDelegatedReader);
        Assert.Equal(TenantB, run.Context.TargetTenantId);
    }

    // The peer benchmark is one tenant-scoped route for every caller: a delegated reader reaches a managed
    // tenant's comparison as a reader (never as a Global Admin), and the function applies the visibility rule.
    [Fact]
    public async Task Invoke_PeerBenchmark_ManagedTenant_DelegatedReader_IsAdmitted()
    {
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var run = await InvokeAsync(h, "/api/metrics/peer-benchmark", $"?tenantId={TenantB}",
            AuthedPrincipal(TenantA, "msp@partner.example"));

        Assert.True(run.NextCalled);
        Assert.True(run.Context!.IsDelegatedReader);
        Assert.False(run.Context.IsGlobalAdmin);
        Assert.Equal(TenantB, run.Context.TargetTenantId);
    }

    [Fact]
    public async Task Invoke_PeerBenchmark_UnmanagedTenant_DelegatedReader_IsForbidden()
    {
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var run = await InvokeAsync(h, "/api/metrics/peer-benchmark", "?tenantId=33333333-3333-3333-3333-333333333333",
            AuthedPrincipal(TenantA, "msp@partner.example"));

        Assert.False(run.NextCalled);
        Assert.Equal(403, run.StatusCode);
    }

    [Theory]
    [InlineData("?tenantId=22222222-2222-2222-2222-222222222222")]
    [InlineData("?tenantId=22222222-2222-2222-2222-222222222222&tenantId=33333333-3333-3333-3333-333333333333")]
    [InlineData("?tenantid=22222222-2222-2222-2222-222222222222&TENANTID=33333333-3333-3333-3333-333333333333")]
    [InlineData("?tenantId=&tenantId=33333333-3333-3333-3333-333333333333")]
    // Encoded keys: %49 is 'I' on both paths. Only HttpUtility decodes the non-standard %u0049, but the handler
    // parses Url.Query, where System.Uri has already escaped the stray '%' — neither path sees a tenantId.
    [InlineData("?tenant%49d=22222222-2222-2222-2222-222222222222")]
    [InlineData("?tenant%u0049d=22222222-2222-2222-2222-222222222222")]
    public async Task Invoke_TargetTenantId_IsTheValueTheHandlerReads(string queryString)
    {
        const string path = "/api/global/metrics/fleet-health";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var run = await InvokeAsync(h, path, queryString, AuthedPrincipal(TenantA, "ga@vendor.example"));

        // The handler's view: req.Query over the request Url (QueryParamGuardTests pins that implementation).
        var handlerRequest = new Mock<Microsoft.Azure.Functions.Worker.Http.HttpRequestData>(Mock.Of<FunctionContext>()) { CallBase = true };
        handlerRequest.SetupGet(r => r.Url).Returns(new Uri("https://localhost" + path + queryString));
        var handlerTenantId = handlerRequest.Object.Query["tenantId"];

        Assert.True(run.NextCalled);
        Assert.Equal(string.IsNullOrWhiteSpace(handlerTenantId) ? TenantA : handlerTenantId, run.Context!.TargetTenantId);
    }

    [Fact]
    public async Task Delegated_CustomsArchive_OnManagedTenant_IsForbidden_ExcludeDelegated()
    {
        // customs-archive is offboarding cleanup (platform-operational) — GA/Reader-only via the
        // excludeDelegated flag, even though it is GlobalReadOrAdmin + RouteParam (a delegated read-tier
        // scoped route). A delegated admin with the archived tenant in scope is still denied. This is the
        // None-equivalent for a {tenantId} route (which the convention test forbids from being None).
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync(
            "GET", $"/api/global/customs-archive/{TenantB}/hist-1", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_DeletionManifests_OnManagedTenant_IsForbidden_ExcludeDelegated()
    {
        // global/tenants/{tenantId}/deletion-manifests is platform-operational (cascade-delete restore prep) —
        // excludeDelegated keeps it GA/Reader-only despite being a delegated read-tier RouteParam route.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync(
            "GET", $"/api/global/tenants/{TenantB}/deletion-manifests", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Delegated_DelegatedSlots_OnManagedTenant_IsForbidden_ExcludeDelegated()
    {
        // global/delegated-slots/{tenantId} is the operator's slot accounting of a MANAGING tenant —
        // platform-operational, never a managed customer's telemetry; excludeDelegated keeps it GA/Reader-only.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync(
            "GET", $"/api/global/delegated-slots/{TenantB}", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task GlobalReader_DelegatedSlots_IsAllowed()
    {
        const string upn = "reader@vendor.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync(
            "GET", $"/api/global/delegated-slots/{TenantB}", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    [Fact]
    public async Task Delegated_PreviewNotificationEmail_OnManagedTenant_IsForbidden_ExcludeDelegated()
    {
        // preview/notification-email/{tenantId} is the platform's private-preview welcome-email config (a GA
        // ONBOARDING artifact, not the tenant's operational data) — excludeDelegated keeps it GA/Reader-only.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync(
            "GET", $"/api/preview/notification-email/{TenantB}", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public void PreviewNotificationEmails_PluralRoute_DoesNotResolveToPerTenantEntry()
    {
        // The cross-tenant address map sits one character away from the per-tenant read
        // (notification-email/{tenantId}). If the plural path ever resolved to that entry, the
        // middleware would demand a tenantId the route does not carry — and RouteParam scoping
        // would hand a delegated caller a rescue path into the whole map.
        var plural = EndpointAccessPolicyCatalog.FindPolicy("GET", "/api/preview/notification-emails");
        Assert.NotNull(plural);
        Assert.Equal("preview/notification-emails", plural!.RouteTemplate);
        Assert.Equal(TenantScoping.None, plural.TenantScoping);

        // …and the per-tenant route is unaffected by the new sibling.
        var single = EndpointAccessPolicyCatalog.FindPolicy("GET", "/api/preview/notification-email/tid-1");
        Assert.NotNull(single);
        Assert.Equal("preview/notification-email/{tenantId}", single!.RouteTemplate);
    }

    [Fact]
    public async Task GlobalReader_ExcludeDelegatedRoutes_StillAllowed()
    {
        // excludeDelegated removes ONLY the delegated rescue — the read-only Global Reader (and GA) keep
        // these platform-operational reads (mirrors the ops-events / "GA und GA-Reader" intent).
        const string upn = "reader@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var manifests = await h.Middleware.DecideAsync(
            "GET", $"/api/global/tenants/{TenantB}/deletion-manifests", TenantB, AuthedPrincipal(TenantA, upn));
        var archive = await h.Middleware.DecideAsync(
            "GET", $"/api/global/customs-archive/{TenantB}/hist-1", TenantB, AuthedPrincipal(TenantA, upn));
        var previewEmail = await h.Middleware.DecideAsync(
            "GET", $"/api/preview/notification-email/{TenantB}", TenantB, AuthedPrincipal(TenantA, upn));

        Assert.True(manifests.Allowed);
        Assert.True(archive.Allowed);
        Assert.True(previewEmail.Allowed);
    }

    [Fact]
    public async Task GlobalReader_AggregateGlobalEndpoint_StillWorks()
    {
        // Regression: recataloging SAFE routes to QueryParam must not change full-platform behavior.
        // A Global Reader hitting the aggregate path (no tenantId) is still allowed (HasGlobalScope bypass).
        const string upn = "reader@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync("GET", "/api/global/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    // ── Catalog contract: which global routes are delegated-accessible (single-tenant) vs aggregate-only ──
    // QueryParam/RouteParam on a GlobalReadOrAdmin route == "handler restricts to the named tenant" ==
    // reachable by a delegated admin. None == aggregate-only == GA/Reader-only. Pins the leak-critical split.

    [Theory]
    // SAFE — opened to delegated single-tenant access. (global/sessions + global/stats/sessions moved to
    // the GlobalReadOrDelegatedSubset tier — see GlobalSessions_IsBoundedSubsetTier below.)
    [InlineData("GET", "/api/global/audit/logs", TenantScoping.QueryParam)]
    [InlineData("GET", "/api/global/metrics/app", TenantScoping.QueryParam)]
    [InlineData("GET", "/api/global/metrics/agent-efficiency", TenantScoping.QueryParam)]
    [InlineData("GET", "/api/global/metrics/fleet-health", TenantScoping.QueryParam)]
    [InlineData("GET", "/api/global/metrics/summary", TenantScoping.QueryParam)]
    [InlineData("GET", "/api/global/search/sessions", TenantScoping.QueryParam)]
    // AGGREGATE-ONLY or GA/Reader-ONLY-by-intent — MUST stay None (unreachable by delegated):
    [InlineData("GET", "/api/global/presence", TenantScoping.None)]
    [InlineData("GET", "/api/global/metrics/platform", TenantScoping.None)]
    [InlineData("GET", "/api/global/distress-reports", TenantScoping.None)]
    // ops-events is platform-OPERATIONAL data — GA/Reader-only by intent (not a can't-bound limit), so None.
    [InlineData("GET", "/api/global/ops-events", TenantScoping.None)]
    // Every tenant's use side by side (names, enrollments, portal users) — an operator view, never an MSP's.
    [InlineData("GET", "/api/global/metrics/tenant-activity", TenantScoping.None)]
    // The tenants that left, by name — an operator view, never an MSP's.
    [InlineData("GET", "/api/global/metrics/offboarded-tenants", TenantScoping.None)]
    // The backend address of every tenant's devices side by side — an operator view, never an MSP's.
    [InlineData("GET", "/api/global/metrics/tenant-device-endpoints", TenantScoping.None)]
    // Operator reads with a ?tenantId= filter: OperatorFilterReads above.
    public void GlobalRoute_DelegatedAccessibility_MatchesContract(string method, string path, TenantScoping expected)
    {
        var entry = EndpointAccessPolicyCatalog.FindPolicy(method, path);
        Assert.NotNull(entry);
        Assert.Equal(EndpointPolicy.GlobalReadOrAdmin, entry!.Policy);
        Assert.Equal(expected, entry.TenantScoping);
    }

    // ── Catalog ratchet: every platform route a delegated (MSP) caller reaches is a deliberate entry ──
    // QueryParam/RouteParam on a GlobalReadOrAdmin route admits a delegated reader of the named tenant, whether the
    // author meant an authorization scope or only a handler-side filter — that is how session reports and a tenant's
    // MCP accounts once reached MSP callers. A route belongs on this list only if its handler binds to the named
    // tenant AND returns that tenant's own data: no operator notes or review comments, no contact data, no account
    // lists, no platform-internal diagnostics. Anything else stays None (the handler can still read ?tenantId=
    // itself) or carries excludeDelegated. The subset tier admits a delegated caller on the bounded aggregate.
    private static readonly string[] DelegatedReachablePlatformRoutes =
    {
        "GET config/all",
        "GET global/apps/analytics",
        "GET global/apps/list",
        "GET global/apps/sessions",
        "GET global/audit/logs",
        "GET global/metrics/agent-efficiency",
        "GET global/metrics/app",
        "GET global/metrics/device-journeys",
        "GET global/metrics/fleet-health",
        "GET global/metrics/geographic",
        "GET global/metrics/geographic/sessions",
        "GET global/metrics/rule-stats",
        "GET global/metrics/sla",
        "GET global/metrics/summary",
        "GET global/metrics/time-attribution",
        "GET global/metrics/usage",
        "GET global/metrics/vulnerability",
        "GET global/raw/events",
        "GET global/raw/sessions",
        "GET global/rules/analyze",
        "GET global/rules/gather",
        "GET global/search/sessions",
        "GET global/search/sessions-by-cve",
        "GET global/search/sessions-by-event",
        "GET global/session-annotations",
        "GET global/sessions",
        "GET global/stats/sessions",
        "GET vulnerability/software-inventory",
    };

    [Fact]
    public void DelegatedReachablePlatformRoutes_AreTheSanctionedSet()
    {
        var reachable = EndpointAccessPolicyCatalog.Entries
            .Where(e => e.Policy == EndpointPolicy.GlobalReadOrDelegatedSubset
                || (e.Policy == EndpointPolicy.GlobalReadOrAdmin
                    && (e.TenantScoping is TenantScoping.QueryParam or TenantScoping.RouteParam)
                    && !e.ExcludeDelegated))
            .Select(e => $"{e.HttpMethod} {e.RouteTemplate}")
            .ToArray();

        var added = reachable.Except(DelegatedReachablePlatformRoutes).ToArray();
        var removed = DelegatedReachablePlatformRoutes.Except(reachable).ToArray();
        Assert.True(added.Length == 0 && removed.Length == 0,
            $"Delegated-reachable platform routes changed. Added: [{string.Join(", ", added)}] — decide per the rule " +
            $"above (None / excludeDelegated, or add it to the list). Removed: [{string.Join(", ", removed)}].");
    }

    // ── Catalog contract: platform-operational GA/Reader-only reads carry ExcludeDelegated ──
    // The None-equivalent for {tenantId}-RouteParam routes (which the {tenantId}-convention forbids from
    // being None): GlobalReadOrAdmin keeps GA + read-only Reader, ExcludeDelegated removes the delegated rescue.

    [Theory]
    [InlineData("GET", "/api/global/customs-archive")]
    [InlineData("GET", "/api/global/customs-archive/tid-1/hist-1")]
    [InlineData("GET", "/api/global/customs-archive/tid-1/hist-1/arc-1")]
    [InlineData("GET", "/api/global/tenants/tid-1/deletion-manifests")]
    [InlineData("GET", "/api/preview/notification-email/tid-1")]
    [InlineData("GET", "/api/preview/notification-emails")]
    public void PlatformOperationalReads_ExcludeDelegated(string method, string path)
    {
        var entry = EndpointAccessPolicyCatalog.FindPolicy(method, path);
        Assert.NotNull(entry);
        Assert.Equal(EndpointPolicy.GlobalReadOrAdmin, entry!.Policy);
        Assert.True(entry.ExcludeDelegated);
    }

    // ── Phase 2b: config/all is a bounded-subset aggregate (GlobalReadOrDelegatedSubset) ──

    [Fact]
    public void ConfigAll_IsGlobalReadOrDelegatedSubsetTier()
    {
        var entry = EndpointAccessPolicyCatalog.FindPolicy("GET", "/api/config/all");
        Assert.NotNull(entry);
        Assert.Equal(EndpointPolicy.GlobalReadOrDelegatedSubset, entry!.Policy);
    }

    [Fact]
    public async Task Delegated_ConfigAll_IsAdmitted_WithBoundedSubset()
    {
        // A delegated admin may list ITS tenants via config/all — the middleware publishes the managed set
        // on AllowedTenantIds and the handler binds the response to it.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);

        var result = await h.Middleware.DecideAsync("GET", "/api/config/all", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        var rc = result.Context!;
        Assert.True(rc.IsDelegatedReader);
        Assert.False(rc.IsGlobalReader);
        Assert.NotNull(rc.AllowedTenantIds);
        Assert.Contains(TenantB.ToLowerInvariant(), rc.AllowedTenantIds!);
    }

    [Fact]
    public async Task GlobalAdmin_ConfigAll_IsUnbounded()
    {
        // A Global Admin sees ALL tenants: no AllowedTenantIds bound is published (handler does not filter).
        const string upn = "ga@contoso.com";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var result = await h.Middleware.DecideAsync("GET", "/api/config/all", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.True(result.Context!.IsGlobalAdmin);
        Assert.Null(result.Context!.AllowedTenantIds);
    }

    [Fact]
    public async Task NonDelegatedNonGlobal_ConfigAll_IsForbidden()
    {
        // A plain tenant admin (no delegated assignment, no platform role) cannot list tenants.
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);

        var result = await h.Middleware.DecideAsync("GET", "/api/config/all", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
    }

    // ── Empty-UPN contract for device / anonymous routes ───────────────────────────
    //
    // UserRateLimitMiddleware buckets on RequestContext.UserPrincipalName and skips only when it is
    // EMPTY. Publishing the "anonymous" placeholder there collapsed every agent of every tenant into a
    // single shared user_ratelimit_anonymous bucket, which 429'd agent telemetry fleet-wide once the
    // per-user limit was reached. These tests pin the contract: no JWT ⇒ empty UPN.

    [Theory]
    [InlineData("POST", "/api/agent/telemetry")]
    [InlineData("GET", "/api/agent/config")]
    [InlineData("POST", "/api/agent/register-session")]
    [InlineData("POST", "/api/agent/upload-url")]
    [InlineData("POST", "/api/agent/error")]
    [InlineData("POST", "/api/bootstrap/register-session")]
    [InlineData("GET", "/api/bootstrap/config")]
    [InlineData("POST", "/api/bootstrap/error")]
    [InlineData("POST", "/api/bootstrap/telemetry")]
    [InlineData("POST", "/api/bootstrap/upload-url")]
    public async Task DeviceRoute_WithoutJwt_PublishesEmptyUpn(string method, string path)
    {
        var h = BuildHarness();

        var result = await h.Middleware.DecideAsync(method, path, null, principal: null);

        Assert.True(result.Allowed);
        // The rate-limit bucket key: empty means "no user bucket applies to this call".
        Assert.Equal(string.Empty, result.Context!.UserPrincipalName);
        // The placeholder still renders in log lines — it just never reaches the RequestContext.
        Assert.Equal("anonymous", result.UserIdentifier);
    }

    [Theory]
    [InlineData("GET", "/api/health")]
    [InlineData("GET", "/api/stats/platform")]
    [InlineData("POST", "/api/agent/distress")]
    [InlineData("GET", "/api/diagnostics/download")]
    public async Task AnonymousRoute_WithoutJwt_PublishesEmptyUpn(string method, string path)
    {
        var h = BuildHarness();

        var result = await h.Middleware.DecideAsync(method, path, null, principal: null);

        Assert.True(result.Allowed);
        Assert.Equal(string.Empty, result.Context!.UserPrincipalName);
    }

    [Fact]
    public async Task AuthenticatedRoute_StillPublishesTheRealUpn()
    {
        // Guard the other direction: the fix must not blank the UPN for genuine JWT callers, or
        // per-user rate limiting and presence tracking would silently stop working.
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);

        var result = await h.Middleware.DecideAsync("GET", "/api/notifications", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.Equal(upn, result.Context!.UserPrincipalName);
        // Throttle identity prefers the oid — unique per account, so two tenants sharing a UPN string
        // (the API accepts tokens from any tenant) no longer share a bucket.
        Assert.Equal(TestOid, result.Context!.CallerId);
        Assert.Equal(TestOid, result.Context!.ObjectId);
    }

    // ── CallerId: throttle identity survives tokens that carry no UPN ──────────────
    //
    // AuthenticationMiddleware validates issuer/audience/lifetime/signature but requires NO upn and no
    // scp, so an app-only (client-credentials) token authenticates and reaches every AuthenticatedUser
    // route (feedback, realtime/negotiate, progress/*, health/detailed, …). UserRateLimitMiddleware
    // skips on an EMPTY throttle identity — so if CallerId fell back to the (absent) UPN, those tokens
    // would bypass rate limiting entirely. These tests pin the fallback chain.

    /// <summary>Principal with a tid but NO upn/preferred_username — shaped like an app-only token.</summary>
    private static ClaimsPrincipal AppOnlyPrincipal(string tenantId, params (string Type, string Value)[] claims)
    {
        var all = new List<Claim> { new("tid", tenantId) };
        all.AddRange(claims.Select(c => new Claim(c.Type, c.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(all, "TestAuth"));
    }

    [Theory]
    [InlineData("oid", "aaaaaaaa-0000-0000-0000-000000000001")]
    [InlineData("http://schemas.microsoft.com/identity/claims/objectidentifier", "aaaaaaaa-0000-0000-0000-000000000002")]
    [InlineData("sub", "subject-abc")]
    [InlineData("appid", "bbbbbbbb-0000-0000-0000-000000000003")]
    [InlineData("azp", "cccccccc-0000-0000-0000-000000000004")]
    public async Task AuthenticatedUserRoute_TokenWithoutUpn_StillGetsAThrottleIdentity(string claimType, string claimValue)
    {
        var h = BuildHarness();

        // /api/feedback/status is AuthenticatedUser — admits ANY valid principal, role unresolved.
        var result = await h.Middleware.DecideAsync(
            "GET", "/api/feedback/status", null, AppOnlyPrincipal(TenantA, (claimType, claimValue)));

        Assert.True(result.Allowed);
        // No UPN to report — audit/presence correctly see nothing...
        Assert.Equal(string.Empty, result.Context!.UserPrincipalName);
        // ...but the throttle still has something stable to bucket on.
        Assert.Equal(claimValue, result.Context!.CallerId);
    }

    [Fact]
    public async Task AuthenticatedUserRoute_TokenWithoutUpn_PrefersOidOverSubAndAppId()
    {
        var h = BuildHarness();
        var principal = AppOnlyPrincipal(TenantA,
            ("appid", "cccccccc-0000-0000-0000-000000000009"),
            ("sub", "subject-xyz"),
            ("oid", "aaaaaaaa-0000-0000-0000-00000000000a"));

        var result = await h.Middleware.DecideAsync("GET", "/api/feedback/status", null, principal);

        Assert.True(result.Allowed);
        Assert.Equal("aaaaaaaa-0000-0000-0000-00000000000a", result.Context!.CallerId);
    }

    [Fact]
    public async Task AuthenticatedUserRoute_TokenWithNoIdentifyingClaim_FailsClosedToASharedBucket()
    {
        // Pathological (every real Entra token has a sub): must NOT resolve to empty, because empty
        // means "skip the limiter". A shared bucket is the safe answer.
        var h = BuildHarness();

        var result = await h.Middleware.DecideAsync(
            "GET", "/api/feedback/status", null, AppOnlyPrincipal(TenantA));

        Assert.True(result.Allowed);
        Assert.NotEqual(string.Empty, result.Context!.CallerId);
        Assert.Equal(PolicyEnforcementMiddleware.UnidentifiedCallerBucket, result.Context!.CallerId);
        // Never reuse the log placeholder as a bucket key — that was the original fleet-wide collapse.
        Assert.NotEqual("anonymous", result.Context!.CallerId);
    }

    [Theory]
    [InlineData("POST", "/api/agent/telemetry")]
    [InlineData("GET", "/api/health")]
    [InlineData("GET", "/api/stats/platform")]
    public async Task UnauthenticatedRoute_HasEmptyCallerId(string method, string path)
    {
        // Empty CallerId is the ONLY signal that skips the user limiter — it must mean
        // "no JWT at all", never "authenticated but unnamed".
        var h = BuildHarness();

        var result = await h.Middleware.DecideAsync(method, path, null, principal: null);

        Assert.True(result.Allowed);
        Assert.Equal(string.Empty, result.Context!.CallerId);
    }

    // ── CallerIsGlobalAdmin: the throttle role follows the caller on every signed-in tier ──────────
    //
    // UserRateLimitMiddleware and McpQuotaEnforcementMiddleware give the Global Admin its budget off this flag.
    // All routes of a surface count into one bucket, so a single tier that names a Global Admin a customer (plain
    // AuthenticatedUser resolves no role: the MCP access check, the health routes) refuses the operator there.

    /// <summary>One route per tier that admits a signed-in caller.</summary>
    public static TheoryData<EndpointPolicy, string, string> SignedInTierRoutes
    {
        get
        {
            var rows = new TheoryData<EndpointPolicy, string, string>
            {
                { EndpointPolicy.AuthenticatedUser, "GET", "/api/auth/mcp" },
                { EndpointPolicy.GlobalReadOrAdmin, "GET", "/api/auth/global-admins" },
                { EndpointPolicy.GlobalReadOrDelegatedSubset, "GET", "/api/config/all" },
                { EndpointPolicy.GlobalAdminOnly, "GET", "/api/global/raw/access-probe" },
            };
            foreach (var row in TenantScopedTierRoutes)
                rows.Add((EndpointPolicy)row[0], (string)row[1], (string)row[2]);
            return rows;
        }
    }

    /// <summary>A new tier fails here until it has a row above (or is a tier without a signed-in caller).</summary>
    [Fact]
    public void SignedInTierRoutes_CoverEveryTierWithASignedInCaller()
    {
        var withoutSignIn = new[] { EndpointPolicy.PublicAnonymous, EndpointPolicy.DeviceOrBootstrapAuth };
        var placed = SignedInTierRoutes.Select(row => (EndpointPolicy)row[0]).Concat(withoutSignIn);

        Assert.Equal(Enum.GetValues<EndpointPolicy>().OrderBy(p => p), placed.OrderBy(p => p));
    }

    [Theory]
    [MemberData(nameof(SignedInTierRoutes))]
    public async Task SignedInTier_GlobalAdmin_IsCallerGlobalAdmin(EndpointPolicy tier, string method, string path)
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);

        var result = await h.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantA, "ga@platform.com"));

        Assert.Equal(tier, EndpointAccessPolicyCatalog.FindPolicy(method, path)!.Policy);
        Assert.True(result.Allowed);
        Assert.True(result.Context!.CallerIsGlobalAdmin);
    }

    [Theory]
    [MemberData(nameof(SignedInTierRoutes))]
    public async Task SignedInTier_GlobalReader_IsNotCallerGlobalAdmin(EndpointPolicy tier, string method, string path)
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalReader);

        var result = await h.Middleware.DecideAsync(method, path, null, AuthedPrincipal(TenantA, "reader@platform.com"));

        Assert.Equal(tier, EndpointAccessPolicyCatalog.FindPolicy(method, path)!.Policy);
        Assert.False(result.Allowed && result.Context!.CallerIsGlobalAdmin);
    }

    [Fact]
    public async Task AuthenticatedUser_TenantUser_IsNotCallerGlobalAdmin()
    {
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, "admin@contoso.com");

        var result = await h.Middleware.DecideAsync("GET", "/api/auth/mcp", null, AuthedPrincipal(TenantA, "admin@contoso.com"));

        Assert.True(result.Allowed);
        Assert.False(result.Context!.CallerIsGlobalAdmin);
    }

    /// <summary>
    /// The throttle role widens no access: the tier still admits a Global Admin as "Authenticated", so a route of
    /// that tier keeps refusing it a foreign tenant.
    /// </summary>
    [Fact]
    public async Task AuthenticatedUser_GlobalAdmin_IsStillAdmittedWithoutPlatformScope()
    {
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        var principal = AuthedPrincipal(TenantA, "ga@platform.com");

        var own = await h.Middleware.DecideAsync("GET", "/api/auth/mcp", null, principal);
        var foreign = await h.Middleware.DecideAsync(
            "GET", $"/api/progress/sessions/{SessionA}/events", TenantB, principal);

        Assert.True(own.Allowed);
        Assert.False(own.Context!.IsGlobalAdmin);
        Assert.False(own.Context!.HasGlobalScope);
        Assert.Equal("Authenticated", own.Context!.UserRole);
        Assert.False(foreign.Allowed);
        Assert.Equal("CrossTenantAccessDenied", foreign.ErrorCode);
    }

    // ── Tenant suspension gate (TenantConfiguration.Disabled / DisabledUntil) ──────────
    // The operator kill-switch must revoke API access on the shared authorization path, not only
    // on the SPA's auth/me probe — a direct REST caller with a valid token must get 403 too.

    private static void AsSuspended(Harness h, string tenantId, DateTime? until = null, string? reason = null) =>
        h.ConfigRepo.Setup(r => r.GetTenantConfigurationAsync(tenantId))
            .ReturnsAsync(new TenantConfiguration
            {
                TenantId = tenantId,
                Disabled = true,
                DisabledUntil = until,
                DisabledReason = reason,
            });

    [Fact]
    public async Task Suspended_HomeTenant_ReadRoute_IsForbidden_WithTenantSuspendedCode()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsSuspended(h, TenantA, until: DateTime.UtcNow.AddDays(30), reason: "Abuse investigation");

        var result = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal("TenantSuspended", result.ErrorCode);
        Assert.Equal("Abuse investigation", result.ErrorMessage);
    }

    [Fact]
    public async Task Suspended_HomeTenant_WriteRoute_IsForbidden()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsSuspended(h, TenantA); // indefinite suspension (no DisabledUntil)

        var result = await h.Middleware.DecideAsync("PATCH", $"/api/config/{TenantA}/fields", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal("TenantSuspended", result.ErrorCode);
    }

    [Fact]
    public async Task Suspended_ExpiredDisabledUntil_IsAllowed()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsSuspended(h, TenantA, until: DateTime.UtcNow.AddMinutes(-1)); // suspension window elapsed

        var result = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    [Fact]
    public async Task Suspended_GlobalAdmin_BypassesGate_ToAdministerTenant()
    {
        const string upn = "ga@platform.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        AsSuspended(h, TenantA);
        AsSuspended(h, TenantB);

        var own = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));
        var cross = await h.Middleware.DecideAsync("PATCH", $"/api/config/{TenantB}/fields", null, AuthedPrincipal(TenantA, upn));

        Assert.True(own.Allowed);
        Assert.True(cross.Allowed);
    }

    [Fact]
    public async Task Suspended_DelegatedReader_TargetTenantSuspended_IsForbidden()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);
        AsSuspended(h, TenantB); // home tenant A is fine, managed target B is suspended

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal("TenantSuspended", result.ErrorCode);
    }

    [Fact]
    public async Task Suspended_DelegatedReader_HomeTenantSuspended_LosesDelegatedReach()
    {
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);
        AsSuspended(h, TenantA); // the MSP's own home tenant is suspended

        var result = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal("TenantSuspended", result.ErrorCode);
    }

    [Fact]
    public async Task Suspended_DeviceRoute_NoPrincipal_GateNotApplied()
    {
        // Anonymous/device routes carry no principal — SecurityValidator owns their tenant gate. The
        // middleware must not touch tenant config here (no tenant to key on).
        var h = BuildHarness();
        AsSuspended(h, TenantA);

        var result = await h.Middleware.DecideAsync("GET", "/api/health", null, null);

        Assert.True(result.Allowed);
        h.ConfigRepo.Verify(r => r.GetTenantConfigurationAsync(It.IsAny<string>()), Times.Never);
    }

    // ── Offboarding tombstone vs. the farewell feedback route (AllowedDuringOffboarding) ──────
    // The offboard endpoint tombstones the tenant (Disabled=true, offboarding reason) BEFORE it answers
    // 202, so the departing admin submits the farewell feedback from an already-suspended tenant. That
    // one route opts out of the tombstone gate; every other route and every other suspension stay closed.

    private static void AsOffboardingTombstone(Harness h, string tenantId) =>
        AsSuspended(h, tenantId, reason: TenantOffboardFunction.OffboardingDisabledReason);

    [Fact]
    public async Task OffboardingTombstone_FeedbackRoute_IsAllowed_ForDepartingTenantAdmin()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsOffboardingTombstone(h, TenantA);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/tenants/{TenantA}/offboard/feedback", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
        Assert.Equal(TenantA, result.Context!.TargetTenantId);
    }

    [Fact]
    public async Task OffboardingTombstone_OtherRoutes_StayForbidden()
    {
        // The opt-out is per route: the same tombstone still closes the rest of the API.
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsOffboardingTombstone(h, TenantA);

        var read = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));
        var write = await h.Middleware.DecideAsync("DELETE", $"/api/tenants/{TenantA}/offboard", null, AuthedPrincipal(TenantA, upn));

        Assert.False(read.Allowed);
        Assert.Equal("TenantSuspended", read.ErrorCode);
        Assert.Equal(TenantOffboardFunction.OffboardingDisabledReason, read.ErrorMessage);
        Assert.False(write.Allowed);
        Assert.Equal("TenantSuspended", write.ErrorCode);
    }

    [Fact]
    public async Task OperatorSuspension_FeedbackRoute_StaysForbidden()
    {
        // The opt-out is for the offboarding tombstone only: a tenant an operator suspended (any other
        // reason) cannot reach the feedback route either — nothing in the flag grants access.
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsSuspended(h, TenantA, reason: "Abuse investigation");

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/tenants/{TenantA}/offboard/feedback", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal("TenantSuspended", result.ErrorCode);
    }

    [Fact]
    public async Task OffboardingTombstone_FeedbackRoute_NonMember_StillNeedsTenantAdmin()
    {
        // Policy tier is untouched by the flag: a plain member (no tenant admin role) is denied by the
        // TenantAdminOrGA tier before the suspension gate is even reached.
        const string upn = "viewer@contoso.com";
        var h = BuildHarness();
        AsOffboardingTombstone(h, TenantA);

        var result = await h.Middleware.DecideAsync(
            "POST", $"/api/tenants/{TenantA}/offboard/feedback", null, AuthedPrincipal(TenantA, upn));

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
        Assert.NotEqual("TenantSuspended", result.ErrorCode);
    }

    // ── Tenant MCP switch (TenantConfiguration.McpDisabled) — the per-request half ────────────
    // The MCP front door (McpUserService) already denies a caller whose home tenant is closed; this gate
    // is what makes the switch hold per request (front-door verdicts are cached) and what keeps a closed
    // tenant out of reach as a TARGET — a delegated read into it, or its rows in the MSP's aggregate.
    // It fires only for requests the MCP server forwards (X-Client-Source: mcp): the switch closes the AI
    // channel, not the tenant's own portal/API access.

    private static void AsMcpDisabled(Harness h, string tenantId, string? reason = null) =>
        h.ConfigRepo.Setup(r => r.GetTenantConfigurationAsync(tenantId))
            .ReturnsAsync(new TenantConfiguration { TenantId = tenantId, McpDisabled = true, McpDisabledReason = reason });

    [Fact]
    public async Task McpDisabled_HomeTenant_McpClient_IsForbidden_WithOperatorReason()
    {
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsMcpDisabled(h, TenantA, reason: "No AI access by customer request");

        var result = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn), isMcpClient: true);

        Assert.False(result.Allowed);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal("McpDisabled", result.ErrorCode);
        Assert.Equal("No AI access by customer request", result.ErrorMessage);
        Assert.Equal("McpDisabled", result.LogReason);
    }

    [Fact]
    public async Task McpDisabled_HomeTenant_PortalClient_IsAllowed()
    {
        // The same caller without the MCP marker is a portal user — the tenant keeps its own data access.
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        AsMcpDisabled(h, TenantA);

        var result = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(result.Allowed);
    }

    [Fact]
    public async Task McpDisabled_GlobalAdmin_McpClient_BypassesGate()
    {
        const string upn = "ga@platform.example";
        var h = BuildHarness();
        h.AsGlobalRole(Constants.GlobalRoles.GlobalAdmin);
        AsMcpDisabled(h, TenantA);
        AsMcpDisabled(h, TenantB);

        var own = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn), isMcpClient: true);
        var cross = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn), isMcpClient: true);

        Assert.True(own.Allowed);
        Assert.True(cross.Allowed);
    }

    [Fact]
    public async Task McpDisabled_DelegatedReader_TargetClosed_IsForbidden()
    {
        // The customer said "no MCP": its MSP cannot read it through MCP either, even with a valid grant.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);
        AsMcpDisabled(h, TenantB, reason: "closed");

        var mcp = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn), isMcpClient: true);
        var portal = await h.Middleware.DecideAsync("GET", $"/api/config/{TenantB}", null, AuthedPrincipal(TenantA, upn));

        Assert.False(mcp.Allowed);
        Assert.Equal("McpDisabled", mcp.ErrorCode);
        Assert.Equal("closed", mcp.ErrorMessage);
        Assert.True(portal.Allowed);
    }

    [Fact]
    public async Task McpDisabled_DelegatedAggregate_McpClient_NarrowsBound_NeverToNull()
    {
        // The bounded fleet aggregate drops the closed tenant instead of failing: the published bound shrinks
        // to the open subset (here: empty) and must never become null — null means "all tenants" downstream.
        const string upn = "msp@partner.example";
        var h = BuildHarness();
        h.AsDelegated(TenantB);
        AsMcpDisabled(h, TenantB);

        var mcp = await h.Middleware.DecideAsync("GET", "/api/global/sessions", null, AuthedPrincipal(TenantA, upn), isMcpClient: true);
        var portal = await h.Middleware.DecideAsync("GET", "/api/global/sessions", null, AuthedPrincipal(TenantA, upn));

        Assert.True(mcp.Allowed);
        Assert.NotNull(mcp.Context!.AllowedTenantIds);
        Assert.Empty(mcp.Context!.AllowedTenantIds!);
        Assert.Contains(TenantB.ToLowerInvariant(), portal.Context!.AllowedTenantIds!);
    }

    [Fact]
    public async Task Suspended_And_McpDisabled_SuspensionWins()
    {
        // Both flags set: the stronger, longer-standing verdict is reported so support reads the right cause.
        const string upn = "admin@contoso.com";
        var h = BuildHarness();
        h.AsTenantAdmin(TenantA, upn);
        h.ConfigRepo.Setup(r => r.GetTenantConfigurationAsync(TenantA))
            .ReturnsAsync(new TenantConfiguration { TenantId = TenantA, Disabled = true, McpDisabled = true });

        var result = await h.Middleware.DecideAsync("GET", "/api/sessions", null, AuthedPrincipal(TenantA, upn), isMcpClient: true);

        Assert.Equal("TenantSuspended", result.ErrorCode);
    }
}
