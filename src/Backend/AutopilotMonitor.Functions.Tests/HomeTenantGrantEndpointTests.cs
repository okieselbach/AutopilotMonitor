using System.Net;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Delegation;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The operator routes that create or move an identity binding (delegated grant, group assignment, rebind) bind a
/// person only in the tenant Microsoft Entra names for the name's domain. Each refusal leaves nothing behind: no
/// binding, no role row, no audit entry. The platform-role and MCP-user grants are pinned next to their own
/// harness (<see cref="AuthFunctionSideEffectTests"/>, <see cref="McpUserServiceIdentityBindingTests"/>).
/// </summary>
public class HomeTenantGrantEndpointTests
{
    private const string Upn = "tech@partner.example";
    private const string Domain = "partner.example";
    /// <summary>The tenant Entra names for <see cref="Domain"/>.</summary>
    private const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    private const string OtherTenant = "22222222-2222-2222-2222-222222222222";
    private const string CustomerTenant = "33333333-3333-3333-3333-333333333333";
    private const string ObjectId = "aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa";
    private const string OtherObjectId = "bbbbbbbb-2222-2222-2222-bbbbbbbbbbbb";
    private const string Operator = "ga@vendor.example";
    private const string GroupId = "tpl-aaaaaaaa";
    private const string AppKey = "app:cccccccc-3333-3333-3333-cccccccccccc";

    private readonly StubEntraDomainOwnerLookup _entra = new StubEntraDomainOwnerLookup().Owns(Domain, HomeTenant);
    private readonly StubAdminIdentityBindingService _bindings = new();
    private readonly Mock<IAdminRepository> _repo = new();
    private readonly Mock<IMaintenanceRepository> _audit = new();
    private readonly Mock<DelegatedSlotService> _slots;
    private readonly FakeSignalRNotificationService _signalR = new();
    private readonly FakeSelfServiceAssignees _selfService = new();

    public HomeTenantGrantEndpointTests()
    {
        _audit.Setup(a => a.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>())).ReturnsAsync(true);
        _repo.Setup(r => r.GetTenantGroupAsync(GroupId))
            .ReturnsAsync(new TenantGroup { GroupId = GroupId, Name = "Support", TenantIds = new List<string> { CustomerTenant } });
        _repo.Setup(r => r.AssignGroupAsync(Upn, GroupId, It.IsAny<string>(), true, Operator)).ReturnsAsync(true);

        _slots = new Mock<DelegatedSlotService>(_repo.Object, Mock.Of<IConfigRepository>(), Mock.Of<IDelegationInvitationRepository>(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<DelegatedSlotService>.Instance, TimeProvider.System) { CallBase = false };
        _slots.Setup(s => s.CheckAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>())).ReturnsAsync((DelegatedSlotViolation?)null);
    }

    private DelegatedAdminService Service() => new(_repo.Object, _bindings, new StubTenantEntitlementService(TenantEdition.Pro),
        new MemoryCache(new MemoryCacheOptions()), NullLogger<DelegatedAdminService>.Instance);

    private LiveStreamRevoker Streams() => new(_signalR, _bindings, NullLogger<LiveStreamRevoker>.Instance);

    private DelegatedAdminManagementFunction DelegatedGrants() => new(
        NullLogger<DelegatedAdminManagementFunction>.Instance, Service(), _entra.Resolver(), _audit.Object, Streams(), _slots.Object);

    private TenantGroupManagementFunction Groups() => new(
        NullLogger<TenantGroupManagementFunction>.Instance, Service(), _entra.Resolver(), _audit.Object, Streams(), _slots.Object,
        TestProConferral.Inert(), _selfService);

    private IdentityBindingManagementFunction Rebinds() => new(
        NullLogger<IdentityBindingManagementFunction>.Instance, _bindings, _entra.Resolver(), _audit.Object, Streams());

    private static (HttpRequestData Req, FunctionContext Ctx) OperatorRequest(object body)
        => EndpointHarness.Request(OtherTenant, jsonBody: TestWire.Serialize(body), requestContext: new RequestContext
        {
            TenantId = OtherTenant, TargetTenantId = OtherTenant, UserPrincipalName = Operator, IsGlobalAdmin = true,
        });

    private void AssertNothingWasWritten()
    {
        Assert.Empty(_bindings.Bindings);
        _repo.Verify(r => r.UpsertDelegatedAdminAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _repo.Verify(r => r.AssignGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
        _audit.Verify(a => a.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()), Times.Never);
        _slots.Verify(s => s.CheckAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>()), Times.Never);
        Assert.Empty(_signalR.DisconnectedUsers);
    }

    /// <summary>The three ways Entra does not confirm a binding: status, code and a word of the reason.</summary>
    public static TheoryData<string, string?, HttpStatusCode, string, string> Refusals() => new()
    {
        // Entra names another tenant than the stated one.
        { Upn, OtherTenant, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, HomeTenant },
        // A typo in the domain: Entra knows no tenant for it, with and without a stated tenant.
        { "tech@partnr.example", null, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, "knows no tenant" },
        { "tech@partnr.example", HomeTenant, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, "knows no tenant" },
        // Entra does not answer.
        { "tech@slow.example", null, HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError, "did not answer" },
        { "tech@slow.example", HomeTenant, HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError, "did not answer" },
    };

    private static void AssertRefused(HttpResponseData response, HttpStatusCode status, string code, string reason)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, EndpointHarness.ErrorCode(response));
        Assert.Contains(reason, EndpointHarness.Text(response, "error"));
    }

    // ── POST global/delegated-admins ─────────────────────────────────────────────

    [Fact]
    public async Task A_delegated_grant_with_the_name_alone_binds_in_the_tenant_Entra_names()
    {
        var (req, ctx) = OperatorRequest(new { upn = Upn, tenantId = CustomerTenant });

        var response = await DelegatedGrants().GrantDelegatedAdmin(req, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HomeTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal((Upn, HomeTenant, (string?)null), Assert.Single(_bindings.Bindings));
        // The slot limit that counts is the one of the tenant the name is bound in.
        _slots.Verify(s => s.CheckAsync(HomeTenant, It.IsAny<IEnumerable<string>>()), Times.Once);
        _audit.Verify(a => a.LogAuditEntryAsync(CustomerTenant, "CREATE", It.IsAny<string>(), Upn, Operator,
            It.Is<Dictionary<string, string>?>(d => d!["HomeTenantId"] == HomeTenant)), Times.Once);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_delegated_grant_Entra_does_not_confirm_is_refused_and_writes_nothing(
        string upn, string? homeTenantId, HttpStatusCode status, string code, string reason)
    {
        _entra.Unanswered("slow.example");
        var (req, ctx) = OperatorRequest(new { upn, tenantId = CustomerTenant, homeTenantId });

        var response = await DelegatedGrants().GrantDelegatedAdmin(req, ctx);

        AssertRefused(response, status, code, reason);
        AssertNothingWasWritten();
    }

    [Fact]
    public async Task A_delegated_grant_naming_tenant_and_object_id_binds_that_account_without_asking_Entra()
    {
        var (req, ctx) = OperatorRequest(new { upn = Upn, tenantId = CustomerTenant, homeTenantId = OtherTenant, objectId = ObjectId });

        var response = await DelegatedGrants().GrantDelegatedAdmin(req, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(OtherTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal((Upn, OtherTenant, (string?)ObjectId), Assert.Single(_bindings.Bindings));
        Assert.Empty(_entra.Asked);
    }

    // ── POST global/tenant-groups/{groupId}/assignees ────────────────────────────

    [Fact]
    public async Task A_group_assignment_with_the_name_alone_binds_in_the_tenant_Entra_names_and_audits_it()
    {
        var (req, ctx) = OperatorRequest(new { upn = Upn });

        var response = await Groups().AssignTenantGroup(req, GroupId, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HomeTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal("Assigned to group", EndpointHarness.Text(response, "message"));
        Assert.Equal((Upn, HomeTenant, (string?)null), Assert.Single(_bindings.Bindings));
        _slots.Verify(s => s.CheckAsync(HomeTenant, It.IsAny<IEnumerable<string>>()), Times.Once);
        _audit.Verify(a => a.LogAuditEntryAsync(CustomerTenant, "CREATE", It.IsAny<string>(), Upn, Operator,
            It.Is<Dictionary<string, string>?>(d => d!["HomeTenantId"] == HomeTenant)), Times.Once);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_group_assignment_Entra_does_not_confirm_is_refused_and_writes_nothing(
        string upn, string? homeTenantId, HttpStatusCode status, string code, string reason)
    {
        _entra.Unanswered("slow.example");
        var (req, ctx) = OperatorRequest(new { upn, homeTenantId });

        var response = await Groups().AssignTenantGroup(req, GroupId, ctx);

        AssertRefused(response, status, code, reason);
        AssertNothingWasWritten();
    }

    [Fact]
    public async Task An_assignment_into_a_self_service_group_answers_with_the_owning_tenant()
    {
        var ownedGroup = Constants.TenantGroupIds.ForHomeTenant(HomeTenant);
        _repo.Setup(r => r.GetTenantGroupAsync(ownedGroup))
            .ReturnsAsync(new TenantGroup { GroupId = ownedGroup, TenantIds = new List<string> { CustomerTenant }, OwnerTenantId = HomeTenant });
        var (req, ctx) = OperatorRequest(new { upn = Upn });

        var response = await Groups().AssignTenantGroup(req, ownedGroup, ctx);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HomeTenant, EndpointHarness.Text(response, "homeTenantId"));
        Assert.Equal((HomeTenant, Upn, Operator, DelegationSelfService.AssigneeReasons.GroupAssigned), Assert.Single(_selfService.Assigned));
    }

    // ── PUT global/identity-bindings/{upn} ───────────────────────────────────────

    private void BoundIn(string key, string tenantId, string? objectId = null)
    {
        _bindings.BoundTenants[key] = tenantId;
        if (objectId != null)
            _bindings.PinnedObjectIds[key] = objectId;
    }

    private void AssertNothingWasRebound()
    {
        Assert.Empty(_bindings.Bindings);
        _audit.Verify(a => a.LogAuditEntryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>()), Times.Never);
        Assert.Empty(_signalR.DisconnectedUsers);
    }

    [Fact]
    public async Task A_rebind_without_an_object_id_goes_to_the_tenant_Entra_names()
    {
        BoundIn(Upn, OtherTenant, ObjectId);
        var (req, ctx) = OperatorRequest(new { homeTenantId = HomeTenant });

        var response = await Rebinds().PutIdentityBinding(req, Upn, ctx);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((Upn, HomeTenant, (string?)null), Assert.Single(_bindings.Bindings));
        Assert.Equal(new[] { SignalRGroupHelper.UserId(OtherTenant, Upn) }, _signalR.DisconnectedUsers);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_rebind_without_an_object_id_Entra_does_not_confirm_is_refused_and_changes_nothing(
        string upn, string? homeTenantId, HttpStatusCode status, string code, string reason)
    {
        _entra.Unanswered("slow.example");
        BoundIn(upn, CustomerTenant);
        // A rebind always states its tenant: a row of the table that states none asks for another tenant here.
        var (req, ctx) = OperatorRequest(new { homeTenantId = homeTenantId ?? OtherTenant });

        var response = await Rebinds().PutIdentityBinding(req, upn, ctx);

        AssertRefused(response, status, code, reason);
        AssertNothingWasRebound();
    }

    [Fact]
    public async Task Clearing_the_pin_of_a_binding_outside_the_tenant_Entra_names_is_refused()
    {
        // An account bound in full outside the tenant of its name's domain: without the object id it would be
        // an open binding there, for whoever signs in first.
        BoundIn(Upn, OtherTenant, ObjectId);
        var (req, ctx) = OperatorRequest(new { homeTenantId = OtherTenant });

        var response = await Rebinds().PutIdentityBinding(req, Upn, ctx);

        AssertRefused(response, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, HomeTenant);
        AssertNothingWasRebound();
    }

    [Theory]
    [InlineData(ObjectId)]
    [InlineData("AAAAAAAA-1111-1111-1111-AAAAAAAAAAAA")]
    [InlineData("{aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa}")]
    [InlineData(" aaaaaaaa111111111111aaaaaaaaaaaa")]
    public async Task A_rebind_to_another_tenant_with_the_stored_object_id_is_400_and_asks_nobody(string objectId)
    {
        // What the rebind form sent before it cleared the field: the stored id, which names the account in the
        // previous tenant. It must not pass as an account stated in full.
        BoundIn(Upn, HomeTenant, ObjectId);
        var (req, ctx) = OperatorRequest(new { homeTenantId = OtherTenant, objectId });

        var response = await Rebinds().PutIdentityBinding(req, Upn, ctx);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(IdentityBindingRules.StoredAccountInOtherTenantMessage, EndpointHarness.Text(response, "error"));
        Assert.Empty(_entra.Asked);
        AssertNothingWasRebound();
    }

    [Fact]
    public async Task A_rebind_naming_another_tenant_and_another_object_id_binds_that_account_without_asking_Entra()
    {
        BoundIn(Upn, HomeTenant, ObjectId);
        var (req, ctx) = OperatorRequest(new { homeTenantId = OtherTenant, objectId = OtherObjectId.ToUpperInvariant() });

        var response = await Rebinds().PutIdentityBinding(req, Upn, ctx);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((Upn, OtherTenant, (string?)OtherObjectId), Assert.Single(_bindings.Bindings));
        Assert.Empty(_entra.Asked);
    }

    [Fact]
    public async Task A_rebind_in_the_same_tenant_with_the_stored_object_id_keeps_the_account()
    {
        BoundIn(Upn, HomeTenant, ObjectId);
        var (req, ctx) = OperatorRequest(new { homeTenantId = HomeTenant, objectId = ObjectId });

        var response = await Rebinds().PutIdentityBinding(req, Upn, ctx);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((Upn, HomeTenant, (string?)ObjectId), Assert.Single(_bindings.Bindings));
    }

    [Fact]
    public async Task An_application_is_rebound_to_the_stated_tenant_without_asking_Entra()
    {
        BoundIn(AppKey, HomeTenant);
        var (req, ctx) = OperatorRequest(new { homeTenantId = OtherTenant });

        var response = await Rebinds().PutIdentityBinding(req, AppKey, ctx);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((AppKey, OtherTenant, (string?)null), Assert.Single(_bindings.Bindings));
        Assert.Empty(_entra.Asked);
    }

    [Theory]
    [InlineData("legacy-key-without-domain")]
    [InlineData("tech@partner")]
    [InlineData("tech@old@partner.example")]
    public async Task A_stored_key_without_a_DNS_domain_is_rebound_only_with_the_account_stated_in_full(string storedKey)
    {
        // A row from before the name check (D-461) stays manageable, but nothing can be asked about its name.
        BoundIn(storedKey, HomeTenant);
        var (unpinned, unpinnedCtx) = OperatorRequest(new { homeTenantId = HomeTenant });
        var (full, fullCtx) = OperatorRequest(new { homeTenantId = HomeTenant, objectId = ObjectId });

        var refused = await Rebinds().PutIdentityBinding(unpinned, storedKey, unpinnedCtx);
        var bound = await Rebinds().PutIdentityBinding(full, storedKey, fullCtx);

        AssertRefused(refused, HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, "knows no tenant");
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);
        Assert.Equal((storedKey, HomeTenant, (string?)ObjectId), Assert.Single(_bindings.Bindings));
    }

    // ── The refusal an operator reads ─────────────────────────────────────────────

    [Fact]
    public void The_refusal_names_the_tenants_and_tells_the_reasons_apart()
    {
        var other = IdentityBindingRules.Refusal(Upn, new HomeTenantRefusal(HomeTenantRefusalReason.OtherTenant, OtherTenant, HomeTenant));
        var none = IdentityBindingRules.Refusal(Upn, new HomeTenantRefusal(HomeTenantRefusalReason.NoTenant, null, null));
        var unanswered = IdentityBindingRules.Refusal(Upn, new HomeTenantRefusal(HomeTenantRefusalReason.NoAnswer, null, null));

        Assert.Equal((HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict), (other.Status, other.Code));
        Assert.Contains(Upn, other.Message);
        Assert.Contains(OtherTenant, other.Message);
        Assert.Contains(HomeTenant, other.Message);
        Assert.Equal((HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict), (none.Status, none.Code));
        Assert.Equal((HttpStatusCode.BadGateway, Constants.ApiErrorCodes.UpstreamError), (unanswered.Status, unanswered.Code));
        Assert.Equal(3, new[] { other.Message, none.Message, unanswered.Message }.Distinct().Count());
    }

    [Fact]
    public void A_refusal_of_an_unknown_reason_is_still_a_refusal()
    {
        var unknown = IdentityBindingRules.Refusal(Upn, new HomeTenantRefusal((HomeTenantRefusalReason)99, null, null));

        Assert.Equal(HttpStatusCode.BadGateway, unknown.Status);
    }
}
