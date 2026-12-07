using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Pins <see cref="AdminIdentityResolver"/>: the home tenant of a name is the tenant Microsoft Entra names for the
/// name's domain. A sign-in recorded under the name never chooses it, whichever tenant it came from, and neither
/// does a tenant the caller states unless Entra names the same one or the caller states the account in full.
/// </summary>
public class AdminIdentityResolverTests
{
    private const string Upn = "msp@partner.example";
    private const string Domain = "partner.example";
    private const string TenantT = "11111111-1111-1111-1111-111111111111";
    private const string TenantB = "22222222-2222-2222-2222-222222222222";
    private const string OidOld = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";
    private const string OidNew = "bbbbbbbb-2222-2222-2222-bbbbbbbbbbbb";
    private const string AppKey = "app:cccccccc-3333-3333-3333-cccccccccccc";

    private static UserSignInIdentity SignIn(string tid, string oid, int daysAgo) => new()
    {
        TenantId = tid, ObjectId = oid, LastLoginAt = DateTime.UtcNow.AddDays(-daysAgo), LoginCount = 1,
    };

    private static StubEntraDomainOwnerLookup EntraNamesT() => new StubEntraDomainOwnerLookup().Owns(Domain, TenantT);

    private static GrantIdentity Bound(BindingResolution resolution)
    {
        Assert.True(resolution.Binds(out var identity, out var refusal), $"refused: {refusal}");
        return identity!;
    }

    private static HomeTenantRefusal Refused(BindingResolution resolution)
    {
        Assert.False(resolution.Binds(out var identity, out var refusal), $"bound to {identity?.TenantId}");
        return refusal!;
    }

    // ---- A sign-in under the name never chooses the tenant -------------------------------------

    [Fact]
    public async Task A_sign_in_recorded_under_the_name_in_another_tenant_never_makes_that_tenant_the_home()
    {
        // The name was only ever seen in tenant B; its domain belongs to tenant T.
        var resolver = EntraNamesT().Resolver(new[] { SignIn(TenantB, OidOld, 1) });

        var identity = Bound(await resolver.ResolveForGrantAsync(Upn, homeTenantId: null, objectId: null));

        Assert.Equal(TenantT, identity.TenantId);
        Assert.Null(identity.ObjectId);
        Assert.Null(identity.SignIn);
    }

    [Fact]
    public async Task A_sign_in_recorded_under_a_name_whose_domain_Entra_does_not_know_binds_nothing()
    {
        var resolver = new StubEntraDomainOwnerLookup().Resolver(new[] { SignIn(TenantB, OidOld, 1) });

        var refusal = Refused(await resolver.ResolveForGrantAsync(Upn, homeTenantId: null, objectId: null));

        Assert.Equal(new HomeTenantRefusal(HomeTenantRefusalReason.NoTenant, StatedTenantId: null, EntraTenantId: null), refusal);
    }

    [Fact]
    public async Task Stating_the_tenant_a_sign_in_came_from_is_refused_when_Entra_names_another()
    {
        var resolver = EntraNamesT().Resolver(new[] { SignIn(TenantB, OidOld, 1) });

        var refusal = Refused(await resolver.ResolveForGrantAsync(Upn, TenantB, objectId: null));

        Assert.Equal(new HomeTenantRefusal(HomeTenantRefusalReason.OtherTenant, TenantB, TenantT), refusal);
    }

    // ---- Name only ------------------------------------------------------------------------------

    [Fact]
    public async Task A_name_alone_is_bound_in_the_tenant_Entra_names_and_never_pinned_from_the_history()
    {
        var entra = EntraNamesT();
        var resolver = entra.Resolver(new[] { SignIn(TenantT, OidOld, 30), SignIn(TenantT, OidNew, 1), SignIn(TenantB, OidOld, 0) });

        var identity = Bound(await resolver.ResolveForGrantAsync("MSP@Partner.Example", homeTenantId: null, objectId: null));

        Assert.Equal(TenantT, identity.TenantId);
        Assert.Null(identity.ObjectId);
        // The newest sign-in from the home tenant travels as a hint; the one from tenant B is not it.
        Assert.Equal(OidNew, identity.SignIn!.ObjectId);
        Assert.Equal(new[] { "MSP@Partner.Example" }, entra.Asked);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_tenant_or_object_id_counts_as_not_stated(string blank)
    {
        var identity = Bound(await EntraNamesT().Resolver().ResolveForGrantAsync(Upn, blank, blank));

        Assert.Equal(TenantT, identity.TenantId);
        Assert.Null(identity.ObjectId);
    }

    [Fact]
    public async Task An_object_id_without_a_tenant_pins_the_account_in_the_tenant_Entra_names()
    {
        var entra = EntraNamesT();

        var identity = Bound(await entra.Resolver().ResolveForGrantAsync(Upn, homeTenantId: null, OidNew.ToUpperInvariant()));

        Assert.Equal(TenantT, identity.TenantId);
        Assert.Equal(OidNew, identity.ObjectId);
        Assert.Single(entra.Asked);
    }

    // ---- A stated tenant must be the one Entra names -----------------------------------------------

    [Theory]
    [InlineData(TenantT)]
    [InlineData("11111111-1111-1111-1111-111111111111 ")]
    [InlineData("{11111111-1111-1111-1111-111111111111}")]
    [InlineData("11111111111111111111111111111111")]
    public async Task A_stated_tenant_Entra_names_too_is_bound_in_one_notation(string stated)
    {
        var identity = Bound(await EntraNamesT().Resolver().ResolveForGrantAsync(Upn, stated, objectId: null));

        Assert.Equal(TenantT, identity.TenantId);
    }

    [Fact]
    public async Task A_stated_tenant_is_refused_when_Entra_knows_no_tenant_for_the_domain()
    {
        var refusal = Refused(await new StubEntraDomainOwnerLookup().Resolver().ResolveForGrantAsync(Upn, TenantB, objectId: null));

        Assert.Equal(new HomeTenantRefusal(HomeTenantRefusalReason.NoTenant, TenantB, EntraTenantId: null), refusal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TenantT)]
    public async Task No_answer_from_Entra_binds_nothing_with_or_without_a_stated_tenant(string? stated)
    {
        var resolver = new StubEntraDomainOwnerLookup().Unanswered(Domain).Resolver(new[] { SignIn(TenantT, OidOld, 1) });

        var refusal = Refused(await resolver.ResolveForGrantAsync(Upn, stated, objectId: null));

        Assert.Equal(new HomeTenantRefusal(HomeTenantRefusalReason.NoAnswer, stated, EntraTenantId: null), refusal);
    }

    [Fact]
    public async Task A_lookup_nobody_set_up_binds_nothing()
    {
        var metrics = new Mock<IMetricsRepository>();
        var resolver = new AdminIdentityResolver(metrics.Object, Mock.Of<IEntraDomainOwnerLookup>(), Mock.Of<ILogger<AdminIdentityResolver>>());

        var refusal = Refused(await resolver.ResolveForGrantAsync(Upn, homeTenantId: null, objectId: null));

        Assert.Equal(HomeTenantRefusalReason.NoAnswer, refusal.Reason);
        metrics.Verify(m => m.GetSignInIdentitiesByUpnAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void A_refusal_without_a_reason_reads_as_no_answer()
        => Assert.Equal(HomeTenantRefusalReason.NoAnswer, default(HomeTenantRefusalReason));

    // ---- The account stated in full ------------------------------------------------------------------

    [Fact]
    public async Task Tenant_and_object_id_together_bind_without_asking_Entra_and_leave_a_warning()
    {
        var logger = new Mock<ILogger<AdminIdentityResolver>>();
        var entra = EntraNamesT();

        var identity = Bound(await entra.Resolver(logger: logger.Object).ResolveForGrantAsync(Upn, TenantB.ToUpperInvariant(), OidNew));

        Assert.Equal(TenantB, identity.TenantId);
        Assert.Equal(OidNew, identity.ObjectId);
        Assert.Empty(entra.Asked);
        VerifyExplicitAccountWarning(logger, Times.Once());
    }

    [Fact]
    public async Task A_binding_Entra_was_asked_about_leaves_no_explicit_account_warning()
    {
        var logger = new Mock<ILogger<AdminIdentityResolver>>();

        Bound(await EntraNamesT().Resolver(logger: logger.Object).ResolveForGrantAsync(Upn, TenantT, objectId: null));
        Bound(await EntraNamesT().Resolver(logger: logger.Object).ResolveForGrantAsync(Upn, homeTenantId: null, OidNew));

        VerifyExplicitAccountWarning(logger, Times.Never());
    }

    private static void VerifyExplicitAccountWarning(Mock<ILogger<AdminIdentityResolver>> logger, Times times)
        => logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state != null && state.ToString()!.Contains("EXPLICIT ACCOUNT")
                && state.ToString()!.Contains(Upn) && state.ToString()!.Contains(TenantB) && state.ToString()!.Contains(OidNew)),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    // ---- Applications have no domain -------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData(OidNew)]
    public async Task An_application_is_bound_in_the_stated_tenant_without_asking_Entra_and_without_a_warning(string? objectId)
    {
        var logger = new Mock<ILogger<AdminIdentityResolver>>();
        var entra = new StubEntraDomainOwnerLookup();

        var identity = Bound(await entra.Resolver(logger: logger.Object).ResolveForGrantAsync(AppKey, TenantB, objectId));

        Assert.Equal(TenantB, identity.TenantId);
        Assert.Equal(objectId, identity.ObjectId);
        Assert.Empty(entra.Asked);
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    [Fact]
    public async Task An_application_without_a_stated_tenant_binds_nothing()
    {
        var refusal = Refused(await new StubEntraDomainOwnerLookup().Resolver().ResolveForGrantAsync(AppKey, homeTenantId: null, objectId: null));

        Assert.Equal(HomeTenantRefusalReason.NoTenant, refusal.Reason);
    }

    // ---- The tenant decision alone (a rebind) ---------------------------------------------------------

    [Fact]
    public async Task The_tenant_decision_alone_reads_no_sign_in_history()
    {
        var metrics = new Mock<IMetricsRepository>();
        var resolver = new AdminIdentityResolver(metrics.Object, EntraNamesT(), Mock.Of<ILogger<AdminIdentityResolver>>());

        var identity = Bound(await resolver.HomeTenantAsync(Upn, TenantT, objectId: null));

        Assert.Equal(new GrantIdentity(TenantT, ObjectId: null, SignIn: null), identity);
        metrics.Verify(m => m.GetSignInIdentitiesByUpnAsync(It.IsAny<string>()), Times.Never);
    }

    // ---- The sign-in hint ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_sign_in_hint_is_the_newest_sign_in_from_the_given_tenant()
    {
        var resolver = EntraNamesT().Resolver(new[] { SignIn(TenantT, OidOld, 30), SignIn(TenantT, OidNew.ToUpperInvariant(), 1), SignIn(TenantB, OidOld, 0) });

        Assert.Equal(OidNew, (await resolver.SignInHintAsync(Upn, TenantT.ToUpperInvariant()))!.ObjectId);
        Assert.Equal(OidOld, (await resolver.SignInHintAsync(Upn, TenantB))!.ObjectId);
        Assert.Null(await resolver.SignInHintAsync(Upn, "33333333-3333-3333-3333-333333333333"));
    }

    // ---- One notation for ids -------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111")]
    [InlineData(" AAAAAAAA-1111-1111-1111-AAAAAAAAAAAA ", "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa")]
    [InlineData("{aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa}", "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa")]
    [InlineData("aaaaaaaa111111111111aaaaaaaaaaaa", "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa")]
    [InlineData(" Not-A-Guid ", "not-a-guid")]
    public void An_id_has_one_notation(string? stated, string? canonical)
        => Assert.Equal(canonical, AdminIdentityResolver.CanonicalId(stated));
}
