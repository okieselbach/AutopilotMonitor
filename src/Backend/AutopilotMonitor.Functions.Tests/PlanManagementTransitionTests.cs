using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Config;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Tests for <see cref="PlanManagementFunction.ApplyPlanChanges"/> — the pure mutation core
/// of the PATCH plan endpoint. Pins the retention-grace anchor lifecycle: an EFFECTIVE
/// Pro→Community transition stamps <see cref="TenantConfiguration.ProDowngradedUtc"/>, any
/// effectively-Pro outcome clears it, and a planTier downgrade under an active trial does
/// NOT stamp (the edition is still Pro — the later trial expiry is the anchor then).
/// </summary>
public class PlanManagementTransitionTests
{
    private static readonly DateTime Now = new(2026, 8, 22, 12, 0, 0, DateTimeKind.Utc);
    private const string Caller = "ga@operator.example";

    private static (TenantEdition Before, TenantEdition After, Dictionary<string, string> Changes) Apply(
        TenantConfiguration config, string? planTier = null, bool trialProvided = false, DateTime? trialExpiresUtc = null)
    {
        var changes = new Dictionary<string, string>();
        var (before, after) = PlanManagementFunction.ApplyPlanChanges(
            config, planTier, trialProvided, trialExpiresUtc, Caller, Now, changes);
        return (before, after, changes);
    }

    [Fact]
    public void Downgrade_ProToCommunity_StampsAnchorAndRecordsChange()
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "pro" };

        var (before, after, changes) = Apply(config, planTier: "community");

        Assert.Equal(TenantEdition.Pro, before);
        Assert.Equal(TenantEdition.Community, after);
        Assert.Equal(Now, config.ProDowngradedUtc);
        Assert.True(changes.ContainsKey("ProDowngradedUtc"));
        Assert.True(changes.ContainsKey("PlanTier"));
    }

    [Fact]
    public void ManagedTenant_PlanTierDowngrade_IsNotAnEffectiveDowngrade_NoAnchor()
    {
        // Conferred Pro keeps the tenant effectively Pro — the plan endpoint sees Pro → Pro, so no
        // grace anchor and no downgrade event; the anchor is stamped when the delegation ends instead.
        var config = new TenantConfiguration
        {
            TenantId = "t1", PlanTier = "pro", ManagedByProTenantId = "11111111-1111-1111-1111-111111111111",
        };

        var (before, after, changes) = Apply(config, planTier: "community");

        Assert.Equal(TenantEdition.Pro, before);
        Assert.Equal(TenantEdition.Pro, after);
        Assert.Null(config.ProDowngradedUtc);
        Assert.False(changes.ContainsKey("ProDowngradedUtc"));
        Assert.Equal("community", config.PlanTier);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void ApplyPayingCustomerChange_RecordsOnlyRealChanges(bool stored, bool requested, bool expectChange)
    {
        var config = new TenantConfiguration { TenantId = "t1", PayingCustomer = stored };
        var changes = new Dictionary<string, string>();

        PlanManagementFunction.ApplyPayingCustomerChange(config, provided: true, requested, changes);

        Assert.Equal(requested, config.PayingCustomer);
        Assert.Equal(expectChange, changes.ContainsKey("PayingCustomer"));
    }

    [Fact]
    public void ApplyPayingCustomerChange_NotProvided_IsNoOp()
    {
        var config = new TenantConfiguration { TenantId = "t1", PayingCustomer = true };
        var changes = new Dictionary<string, string>();

        PlanManagementFunction.ApplyPayingCustomerChange(config, provided: false, payingCustomer: false, changes);

        Assert.True(config.PayingCustomer);
        Assert.Empty(changes);
    }

    [Fact]
    public void Upgrade_CommunityToPro_ClearsAnchor()
    {
        var config = new TenantConfiguration
        {
            TenantId = "t1",
            PlanTier = "community",
            ProDowngradedUtc = Now.AddDays(-10)
        };

        var (_, after, changes) = Apply(config, planTier: "pro");

        Assert.Equal(TenantEdition.Pro, after);
        Assert.Null(config.ProDowngradedUtc);
        Assert.True(changes.ContainsKey("ProDowngradedUtc"));
    }

    [Fact]
    public void Downgrade_WithActiveTrial_DoesNotStamp_EditionStaysPro()
    {
        // planTier drops but the trial keeps the EFFECTIVE edition Pro: no anchor now —
        // the trial's own expiry timestamp anchors the grace later, read-time.
        var config = new TenantConfiguration
        {
            TenantId = "t1",
            PlanTier = "pro",
            TrialExpiresUtc = Now.AddDays(5)
        };

        var (before, after, changes) = Apply(config, planTier: "community");

        Assert.Equal(TenantEdition.Pro, before);
        Assert.Equal(TenantEdition.Pro, after);
        Assert.Null(config.ProDowngradedUtc);
        Assert.False(changes.ContainsKey("ProDowngradedUtc"));
    }

    [Fact]
    public void EndingTrialExplicitly_StampsAnchor()
    {
        // GA sets trialExpiresUtc: null on a trial-Pro tenant — TrialExpiresUtc is gone, so
        // WITHOUT the explicit stamp the grace would have no anchor at all.
        var config = new TenantConfiguration
        {
            TenantId = "t1",
            PlanTier = "free",
            TrialExpiresUtc = Now.AddDays(5)
        };

        var (before, after, _) = Apply(config, trialProvided: true, trialExpiresUtc: null);

        Assert.Equal(TenantEdition.Pro, before);
        Assert.Equal(TenantEdition.Community, after);
        Assert.Equal(Now, config.ProDowngradedUtc);
        Assert.Null(config.TrialExpiresUtc);
    }

    [Fact]
    public void GrantingTrial_ToDowngradedTenant_ClearsAnchor()
    {
        var config = new TenantConfiguration
        {
            TenantId = "t1",
            PlanTier = "community",
            ProDowngradedUtc = Now.AddDays(-10)
        };

        var (_, after, _) = Apply(config, trialProvided: true, trialExpiresUtc: Now.AddDays(30));

        Assert.Equal(TenantEdition.Pro, after);
        Assert.Null(config.ProDowngradedUtc);
        Assert.Equal(Caller, config.TrialGrantedBy);
    }

    [Fact]
    public void NoOpPatch_SameTier_RecordsNothing()
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "community" };

        var (before, after, changes) = Apply(config, planTier: "community");

        Assert.Equal(TenantEdition.Community, before);
        Assert.Equal(TenantEdition.Community, after);
        Assert.Empty(changes);
        Assert.Null(config.ProDowngradedUtc);
    }

    [Fact]
    public void RepeatedDowngradeAfterReUpgrade_RestampsWithNewTimestamp()
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "pro" };

        Apply(config, planTier: "community");
        Assert.Equal(Now, config.ProDowngradedUtc);

        Apply(config, planTier: "pro");
        Assert.Null(config.ProDowngradedUtc);

        var changes = new Dictionary<string, string>();
        var later = Now.AddDays(40);
        PlanManagementFunction.ApplyPlanChanges(config, "community", false, null, Caller, later, changes);
        Assert.Equal(later, config.ProDowngradedUtc);
    }

    // ── Delegated (MSP) slot override ────────────────────────────────────────────

    [Fact]
    public void SlotChange_NotProvided_IsANoOp()
    {
        var config = new TenantConfiguration { TenantId = "t1", MaxDelegatedTenantsOverride = 3 };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyDelegatedSlotChange(config, provided: false, maxDelegatedTenants: null, changes);
        Assert.Equal(3, config.MaxDelegatedTenantsOverride);
        Assert.Empty(changes);
    }

    [Fact]
    public void SlotChange_SetFromCatalog_RecordsAndApplies()
    {
        var config = new TenantConfiguration { TenantId = "t1" };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyDelegatedSlotChange(config, provided: true, maxDelegatedTenants: 4, changes);
        Assert.Equal(4, config.MaxDelegatedTenantsOverride);
        Assert.Equal("(catalog) -> 4", changes["MaxDelegatedTenantsOverride"]);
    }

    [Fact]
    public void SlotChange_ClearToCatalog_RecordsAndApplies()
    {
        var config = new TenantConfiguration { TenantId = "t1", MaxDelegatedTenantsOverride = 4 };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyDelegatedSlotChange(config, provided: true, maxDelegatedTenants: null, changes);
        Assert.Null(config.MaxDelegatedTenantsOverride);
        Assert.Equal("4 -> (catalog)", changes["MaxDelegatedTenantsOverride"]);
    }

    [Fact]
    public void SlotChange_SameValue_RecordsNothing()
    {
        var config = new TenantConfiguration { TenantId = "t1", MaxDelegatedTenantsOverride = 4 };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyDelegatedSlotChange(config, provided: true, maxDelegatedTenants: 4, changes);
        Assert.Empty(changes);
    }

    // ── Tenant-wide MCP usage-plan override ──────────────────────────────────────

    [Fact]
    public void McpPlanChange_NotProvided_IsANoOp()
    {
        var config = new TenantConfiguration { TenantId = "t1", McpUsagePlanOverride = "msp" };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyMcpUsagePlanChange(config, provided: false, mcpUsagePlan: null, changes);
        Assert.Equal("msp", config.McpUsagePlanOverride);
        Assert.Empty(changes);
    }

    [Fact]
    public void McpPlanChange_SetFromDefault_NormalizesRecordsAndApplies()
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "pro" };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyMcpUsagePlanChange(config, provided: true, mcpUsagePlan: " MSP ", changes);
        Assert.Equal("msp", config.McpUsagePlanOverride);
        Assert.Equal("(edition default) -> msp", changes["McpUsagePlanOverride"]);
        // The override never touches the edition.
        Assert.Equal("pro", config.PlanTier);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void McpPlanChange_ClearToDefault_RecordsAndApplies(string? cleared)
    {
        var config = new TenantConfiguration { TenantId = "t1", McpUsagePlanOverride = "msp" };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyMcpUsagePlanChange(config, provided: true, mcpUsagePlan: cleared, changes);
        Assert.Null(config.McpUsagePlanOverride);
        Assert.Equal("msp -> (edition default)", changes["McpUsagePlanOverride"]);
    }

    [Fact]
    public void McpPlanChange_SameValue_RecordsNothing()
    {
        var config = new TenantConfiguration { TenantId = "t1", McpUsagePlanOverride = "msp" };
        var changes = new Dictionary<string, string>();
        PlanManagementFunction.ApplyMcpUsagePlanChange(config, provided: true, mcpUsagePlan: "Msp", changes);
        Assert.Equal("msp", config.McpUsagePlanOverride);
        Assert.Empty(changes);
    }

    [Fact]
    public void IsKnownUsagePlan_MatchesDefinitionsCaseInsensitively()
    {
        var definitions = new List<PlanTierDefinition>
        {
            new() { Name = "community" }, new() { Name = "pro" }, new() { Name = " MSP " },
        };
        Assert.True(PlanManagementFunction.IsKnownUsagePlan("msp", definitions));
        Assert.True(PlanManagementFunction.IsKnownUsagePlan("pro", definitions));
        Assert.False(PlanManagementFunction.IsKnownUsagePlan("enterprise", definitions));
        Assert.False(PlanManagementFunction.IsKnownUsagePlan("msp", new List<PlanTierDefinition>()));
    }

    private static string? TrialEndVerdict(
        TenantConfiguration config, string? planTier = null, bool trialProvided = true, DateTime? trialExpiresUtc = null)
        => PlanManagementFunction.EvaluateTrialEndOnPermanentPro(config, planTier, trialProvided, trialExpiresUtc, Now);

    [Theory]
    [InlineData("pro", null)]          // tier stored as Pro, the patch leaves it out
    [InlineData("enterprise", null)]   // legacy permanent tier
    [InlineData("community", "pro")]   // the same patch sets Pro and a trial end
    [InlineData("pro", "pro")]
    public void TrialEnd_NewFutureDateOnPermanentPro_IsRefused(string storedTier, string? patchTier)
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = storedTier };

        Assert.NotNull(TrialEndVerdict(config, patchTier, trialExpiresUtc: Now.AddDays(30)));
    }

    [Fact]
    public void TrialEnd_ExtendingAnExistingDateOnPermanentPro_IsRefused()
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "pro", TrialExpiresUtc = Now.AddDays(5) };

        Assert.NotNull(TrialEndVerdict(config, trialExpiresUtc: Now.AddDays(40)));
    }

    [Fact]
    public void TrialEnd_ConvertingARunningTrialToPro_UnchangedDate_IsAllowed()
    {
        // The editor sends the stored date back with every save.
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "community", TrialExpiresUtc = Now.AddDays(5) };

        Assert.Null(TrialEndVerdict(config, planTier: "pro", trialExpiresUtc: Now.AddDays(5)));
    }

    [Theory]
    [InlineData("community", null)]    // a real trial: Community tier with a trial end
    [InlineData("pro", "community")]   // the fix for the trap: drop the tier, keep the end
    public void TrialEnd_OnACommunityTierAfterThePatch_IsAllowed(string storedTier, string? patchTier)
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = storedTier };

        Assert.Null(TrialEndVerdict(config, patchTier, trialExpiresUtc: Now.AddDays(30)));
    }

    [Fact]
    public void TrialEnd_PastDateOrEndedOrNotProvided_OnPermanentPro_IsAllowed()
    {
        var config = new TenantConfiguration { TenantId = "t1", PlanTier = "pro", TrialExpiresUtc = Now.AddDays(5) };

        Assert.Null(TrialEndVerdict(config, trialExpiresUtc: Now.AddDays(-1)));
        Assert.Null(TrialEndVerdict(config, trialExpiresUtc: Now));
        Assert.Null(TrialEndVerdict(config, trialExpiresUtc: null));
        Assert.Null(TrialEndVerdict(config, trialProvided: false, trialExpiresUtc: Now.AddDays(30)));
    }
}
