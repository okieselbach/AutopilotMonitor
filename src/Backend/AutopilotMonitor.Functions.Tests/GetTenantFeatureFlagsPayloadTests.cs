using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Tests for <see cref="GetTenantFeatureFlagsFunction.BuildPayload"/> projection.
///
/// CORRECTNESS GUARD: <c>/api/config/{tenantId}/feature-flags</c> is gated MemberRead, so every
/// field in this payload is implicitly readable by Operators and Viewers. A regression that
/// adds an admin-sensitive field here (webhook URLs, SAS tokens, admin lists, …) would expose
/// it to every tenant member. These tests lock the field set + nullable-default semantics.
/// </summary>
public class GetTenantFeatureFlagsPayloadTests
{
    private static readonly DateTime Now = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);

    private static JsonElement Serialize(TenantConfiguration config)
    {
        var payload = GetTenantFeatureFlagsFunction.BuildPayload(config, Now);
        var json = TestWire.Serialize(payload);
        return JsonDocument.Parse(json).RootElement;
    }

    [Fact]
    public void Payload_HasExpectedFieldSet_AndNothingElse()
    {
        var element = Serialize(new TenantConfiguration());

        var fieldNames = element.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();

        // CORRECTNESS GUARD: adding a new field to BuildPayload requires updating this test
        // — and that forces a deliberate code review of whether the new field is non-sensitive.
        Assert.Equal(new[]
        {
            // Non-sensitive by review: booleans only, the timestamps stay in the admin-gated config.
            "addOnPermissionMissingBlocksAll",
            // Non-sensitive by review: bool only, exposes no client ids (dual app-reg
            // self-service migration banner).
            "appHomingFunnelActive",
            "bootstrapTokenEnabled",
            "cloudPcPermissionMissing",
            // Non-sensitive by review: bool only ("is a company name set"), never the value
            // itself (admin-gated full config only).
            "companyNameSet",
            // Non-sensitive by review: bool only ("is a contact address set"), never the
            // address itself (admin-gated full config only).
            "contactEmailSet",
            // Non-sensitive by review: bool only ("is any device validation method enabled"),
            // never which one or any Graph detail.
            "deviceValidationEnabled",
            "diagnosticsUploadConfigured",
            "edition",
            // Non-sensitive by review: one of "community" | "plan" | "trial" | "msp" — says WHY the
            // edition applies (the "Pro (MSP)" badge), never who the managing tenant is.
            "editionSource",
            "enableIntegrityBypassAnalyzer",
            "enableSoftwareInventoryAnalyzer",
            "entitlements",
            // Non-sensitive by review: booleans only; the Entra code stays in the admin-gated config.
            "graphAccessAppMissing",
            "graphAccessRejected",
            "intuneDeviceBindingPermissionMissing",
            "isTrial",
            // Non-sensitive by review: bool only, derived from the platform switch, the caller's role
            // and the tenant's exclusion; the exclusion reason stays in the admin-gated config.
            "peerBenchmarkVisible",
            // Non-sensitive by review: booleans only; who hid the guide and when stays in the
            // admin-gated config. hasEnrollmentSessions is absent here: unknown → omitted.
            "setupGuideDismissed",
            "setupGuideHardwareDone",
            "setupGuideSettingsDone",
            "showScriptOutput",
            "trialAvailable",
            // trialExpiresUtc is absent here: the default tenant is not on a trial and the
            // wire options omit null keys (WhenWritingNull) — exactly what production always
            // served. Payload_ActiveTrial_IsTrialWithExpiry pins the key on an active trial.
            "unrestrictedMode",
        }, fieldNames);
    }

    [Fact]
    public void Payload_GraphAccess_SuspicionAloneShowsNothing()
    {
        var element = Serialize(new TenantConfiguration
        {
            ValidateAutopilotDevice = true,
            GraphAccessRejectedSince = Now.AddMinutes(-5),
            GraphAccessRejectedCode = EntraTokenRejection.ServicePrincipalMissingCode,
        });

        Assert.False(element.GetProperty("graphAccessRejected").GetBoolean());
        Assert.False(element.GetProperty("graphAccessAppMissing").GetBoolean());
    }

    [Theory]
    [InlineData(EntraTokenRejection.ServicePrincipalMissingCode, true)]
    [InlineData("AADSTS53003", false)]
    [InlineData(null, false)]
    public void Payload_GraphAccess_ConfirmedShowsTheNotice_AndNamesOnlyTheMissingApp(string? code, bool appMissing)
    {
        var element = Serialize(new TenantConfiguration
        {
            ValidateAutopilotDevice = true,
            GraphAccessRejectedSince = Now.AddHours(-1),
            GraphAccessRejectedCode = code,
            GraphAccessRejectionConfirmedAt = Now.AddMinutes(-45),
        });

        Assert.True(element.GetProperty("graphAccessRejected").GetBoolean());
        Assert.Equal(appMissing, element.GetProperty("graphAccessAppMissing").GetBoolean());
        Assert.DoesNotContain("AADSTS", element.GetRawText());
    }

    [Fact]
    public void Payload_GraphAccess_StaysSilentWithoutDeviceValidation()
    {
        // The switch being off has its own banner; the agent does not depend on Graph then.
        var element = Serialize(new TenantConfiguration
        {
            GraphAccessRejectedSince = Now.AddHours(-1),
            GraphAccessRejectedCode = EntraTokenRejection.ServicePrincipalMissingCode,
            GraphAccessRejectionConfirmedAt = Now.AddMinutes(-45),
        });

        Assert.False(element.GetProperty("graphAccessRejected").GetBoolean());
        Assert.False(element.GetProperty("graphAccessAppMissing").GetBoolean());
    }

    [Fact]
    public void Payload_AddOn_SuspicionAloneShowsNothing()
    {
        var element = Serialize(new TenantConfiguration
        {
            ValidateAutopilotDevice = true,
            ValidateIntuneDeviceBinding = true,
            IntuneDeviceBindingPermissionMissingSince = Now.AddMinutes(-5),
        });

        Assert.False(element.GetProperty("intuneDeviceBindingPermissionMissing").GetBoolean());
        Assert.False(element.GetProperty("addOnPermissionMissingBlocksAll").GetBoolean());
    }

    [Fact]
    public void Payload_AddOn_ConfirmedShowsTheNotice_PerValidation()
    {
        var element = Serialize(new TenantConfiguration
        {
            ValidateAutopilotDevice = true,
            ValidateIntuneDeviceBinding = true,
            ValidateCloudPcDevice = true,
            CloudPcPermissionMissingSince = Now.AddHours(-1),
            CloudPcPermissionMissingConfirmedAt = Now.AddMinutes(-45),
        });

        Assert.True(element.GetProperty("cloudPcPermissionMissing").GetBoolean());
        Assert.False(element.GetProperty("intuneDeviceBindingPermissionMissing").GetBoolean());
        // Autopilot still admits its devices.
        Assert.False(element.GetProperty("addOnPermissionMissingBlocksAll").GetBoolean());
    }

    [Fact]
    public void Payload_AddOn_SwitchingTheValidationOffHidesTheNoticeAtOnce()
    {
        var element = Serialize(new TenantConfiguration
        {
            ValidateAutopilotDevice = true,
            IntuneDeviceBindingPermissionMissingSince = Now.AddHours(-1),
            IntuneDeviceBindingPermissionMissingConfirmedAt = Now.AddMinutes(-45),
        });

        Assert.False(element.GetProperty("intuneDeviceBindingPermissionMissing").GetBoolean());
    }

    [Theory]
    // Only the binding is on: no device can be validated.
    [InlineData(false, false, true)]
    // The Cloud PC check is on and still works for Cloud PCs.
    [InlineData(true, false, false)]
    // Both are on and both are confirmed missing.
    [InlineData(true, true, true)]
    public void Payload_AddOn_BlocksAllOnlyWhenNoOtherValidationAdmits(bool cloudPcOn, bool cloudPcConfirmed, bool blocksAll)
    {
        var element = Serialize(new TenantConfiguration
        {
            ValidateIntuneDeviceBinding = true,
            IntuneDeviceBindingPermissionMissingSince = Now.AddHours(-1),
            IntuneDeviceBindingPermissionMissingConfirmedAt = Now.AddMinutes(-45),
            ValidateCloudPcDevice = cloudPcOn,
            CloudPcPermissionMissingSince = cloudPcConfirmed ? Now.AddHours(-1) : null,
            CloudPcPermissionMissingConfirmedAt = cloudPcConfirmed ? Now.AddMinutes(-45) : null,
        });

        Assert.True(element.GetProperty("intuneDeviceBindingPermissionMissing").GetBoolean());
        Assert.Equal(blocksAll, element.GetProperty("addOnPermissionMissingBlocksAll").GetBoolean());
    }

    [Fact]
    public void Payload_PassesThroughExplicitFieldValues()
    {
        var config = new TenantConfiguration
        {
            PlanTier = "pro", // unrestrictedMode is EFFECTIVE — requires Pro + gate + toggle
            BootstrapTokenEnabled = true,
            ValidateAutopilotDevice = true,
            ShowScriptOutput = false,
            EnableSoftwareInventoryAnalyzer = true,
            EnableIntegrityBypassAnalyzer = false,
            UnrestrictedModeEnabled = true,
            UnrestrictedMode = true,
        };

        var element = Serialize(config);

        Assert.True(element.GetProperty("bootstrapTokenEnabled").GetBoolean());
        Assert.True(element.GetProperty("deviceValidationEnabled").GetBoolean());
        Assert.False(element.GetProperty("showScriptOutput").GetBoolean());
        Assert.True(element.GetProperty("enableSoftwareInventoryAnalyzer").GetBoolean());
        Assert.False(element.GetProperty("enableIntegrityBypassAnalyzer").GetBoolean());
        Assert.True(element.GetProperty("unrestrictedMode").GetBoolean());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Payload_DeviceValidationEnabled_IsAnyMethod_NotJustAutopilot(bool autopilot, bool intuneEnrollment, bool expected)
    {
        // A device-preparation tenant that validates only via Intune enrollment (or device
        // association) must not see the "agent ingestion is blocked" banner.
        var element = Serialize(new TenantConfiguration
        {
            ValidateAutopilotDevice = autopilot,
            ValidateIntuneDeviceBinding = intuneEnrollment,
        });

        Assert.Equal(expected, element.GetProperty("deviceValidationEnabled").GetBoolean());
    }

    // ── Effective feature gates (plan-derived) ──────────────────────────────

    [Fact]
    public void Payload_Bootstrap_IncludedInPro_WithoutGaFlag()
    {
        var element = Serialize(new TenantConfiguration { PlanTier = "pro", BootstrapTokenEnabled = false });
        Assert.True(element.GetProperty("bootstrapTokenEnabled").GetBoolean());
    }

    [Fact]
    public void Payload_Bootstrap_GaFlagStillWorksForCommunity()
    {
        var element = Serialize(new TenantConfiguration { PlanTier = "free", BootstrapTokenEnabled = true });
        Assert.True(element.GetProperty("bootstrapTokenEnabled").GetBoolean());
    }

    [Fact]
    public void Payload_Bootstrap_CommunityWithoutFlag_Disabled()
    {
        var element = Serialize(new TenantConfiguration { PlanTier = "free", BootstrapTokenEnabled = false });
        Assert.False(element.GetProperty("bootstrapTokenEnabled").GetBoolean());
    }

    [Fact]
    public void Payload_UnrestrictedMode_CommunityTenant_ForcedOff_DespiteBothFlags()
    {
        // Fail-closed re-gate: a downgraded/expired tenant keeps its stored flags but the
        // effective value must be false.
        var element = Serialize(new TenantConfiguration
        {
            PlanTier = "free",
            UnrestrictedModeEnabled = true,
            UnrestrictedMode = true,
        });
        Assert.False(element.GetProperty("unrestrictedMode").GetBoolean());
    }

    [Fact]
    public void Payload_UnrestrictedMode_ProWithoutGaGate_Off()
    {
        var element = Serialize(new TenantConfiguration
        {
            PlanTier = "pro",
            UnrestrictedModeEnabled = false,
            UnrestrictedMode = true,
        });
        Assert.False(element.GetProperty("unrestrictedMode").GetBoolean());
    }

    [Fact]
    public void Payload_NullableFlags_FallBackToAgentSideDefaults()
    {
        // ShowScriptOutput / EnableSoftwareInventoryAnalyzer / EnableIntegrityBypassAnalyzer are
        // nullable on the model — null means "use the agent-side default". The endpoint flattens
        // those nulls so the UI does not have to re-derive defaults.
        var config = new TenantConfiguration
        {
            ShowScriptOutput = null,
            EnableSoftwareInventoryAnalyzer = null,
            EnableIntegrityBypassAnalyzer = null,
        };

        var element = Serialize(config);

        Assert.True(element.GetProperty("showScriptOutput").GetBoolean(), "ShowScriptOutput default is true");
        Assert.False(element.GetProperty("enableSoftwareInventoryAnalyzer").GetBoolean(), "SoftwareInventory default is false");
        Assert.True(element.GetProperty("enableIntegrityBypassAnalyzer").GetBoolean(), "IntegrityBypass default is true");
    }

    [Fact]
    public void Payload_DoesNotExposeAdminSensitiveFields()
    {
        // Sentinel: load up the model with values for known-admin-only fields and assert none
        // of those fields leak into the payload. If a future field name lands in the model that
        // happens to collide with an admin-only one here, this test will fail and force review.
        var config = new TenantConfiguration
        {
            DiagnosticsBlobSasUrl = "https://example.blob.core.windows.net/diagnostics?sv=secret-sas-token",
            WebhookUrl = "https://hooks.example.com/services/secret-generic-hook",
            NotificationChannelsJson = "[{\"id\":\"c1\",\"providerType\":2,\"url\":\"https://hooks.example.com/secret-channel-hook\"}]",
        };

        var json = TestWire.Serialize(GetTenantFeatureFlagsFunction.BuildPayload(config, Now));

        Assert.DoesNotContain("secret-sas-token", json);
        Assert.DoesNotContain("secret-generic-hook", json);
        Assert.DoesNotContain("secret-channel-hook", json);
        Assert.DoesNotContain("diagnosticsBlobSasUrl", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("webhookUrl", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("notificationChannelsJson", json, StringComparison.OrdinalIgnoreCase);
    }

    // ── diagnosticsUploadConfigured (drives the session-detail "Collect Logs" button) ──

    [Theory]
    // mode Off (or unset) → never configured, regardless of destination
    [InlineData(null, null, null, false)]
    [InlineData("Off", "https://x.blob.core.windows.net/c?sv=1", "CustomerSas", false)]
    [InlineData("Off", null, "Hosted", false)]
    // mode active + Hosted destination → configured without any SAS
    [InlineData("OnFailure", null, "Hosted", true)]
    [InlineData("Always", null, "Hosted", true)]
    // mode active + CustomerSas → configured only when a SAS URL is present
    [InlineData("OnFailure", "https://x.blob.core.windows.net/c?sv=1", "CustomerSas", true)]
    [InlineData("OnFailure", null, "CustomerSas", false)]
    [InlineData("Always", "", null, false)]
    public void Payload_DiagnosticsUploadConfigured_ModeAndDestinationMatrix(
        string? mode, string? sasUrl, string? destination, bool expected)
    {
        // Null-forgiving: the model declares these non-nullable with defaults, but table
        // round-trips can produce null at runtime — the payload must tolerate that shape.
        var element = Serialize(new TenantConfiguration
        {
            DiagnosticsUploadMode = mode!,
            DiagnosticsBlobSasUrl = sasUrl!,
            DiagnosticsUploadDestination = destination!,
        });

        Assert.Equal(expected, element.GetProperty("diagnosticsUploadConfigured").GetBoolean());
    }

    // ── Edition / trial surface ─────────────────────────────────────────────

    [Fact]
    public void Payload_CommunityDefault_EditionAndTrialAvailability()
    {
        var element = Serialize(new TenantConfiguration()); // PlanTier default "free" → Community

        Assert.Equal("community", element.GetProperty("edition").GetString());
        Assert.False(element.GetProperty("isTrial").GetBoolean());
        Assert.True(element.GetProperty("trialAvailable").GetBoolean());
        Assert.Equal(90, element.GetProperty("entitlements").GetProperty("retentionCapDays").GetInt32());
        Assert.False(element.GetProperty("entitlements").GetProperty("delegatedAdminAllowed").GetBoolean());
        Assert.Equal("community", element.GetProperty("entitlements").GetProperty("mcpUsagePlan").GetString());
        Assert.Equal(0, element.GetProperty("entitlements").GetProperty("maxDelegatedTenants").GetInt32());
    }

    [Fact]
    public void Payload_Entitlements_MaxDelegatedTenants_ProTwo_OverrideWins()
    {
        Assert.Equal(2, Serialize(new TenantConfiguration { PlanTier = "pro" })
            .GetProperty("entitlements").GetProperty("maxDelegatedTenants").GetInt32());
        Assert.Equal(7, Serialize(new TenantConfiguration { PlanTier = "pro", MaxDelegatedTenantsOverride = 7 })
            .GetProperty("entitlements").GetProperty("maxDelegatedTenants").GetInt32());
    }

    [Fact]
    public void Payload_Entitlements_McpUsagePlan_TenantOverrideWins_EditionUnchanged()
    {
        // The tenant-wide plan override changes the plan NAME only — the edition (and every Pro gate) stays.
        var element = Serialize(new TenantConfiguration { PlanTier = "pro", McpUsagePlanOverride = " MSP " });
        Assert.Equal("msp", element.GetProperty("entitlements").GetProperty("mcpUsagePlan").GetString());
        Assert.Equal("pro", element.GetProperty("edition").GetString());

        var community = Serialize(new TenantConfiguration { McpUsagePlanOverride = "msp" });
        Assert.Equal("msp", community.GetProperty("entitlements").GetProperty("mcpUsagePlan").GetString());
        Assert.Equal("community", community.GetProperty("edition").GetString());
    }

    [Theory]
    [InlineData("pro")]
    [InlineData("enterprise")] // legacy stored value resolves — and reports — as "pro"
    public void Payload_PermanentProTier_NotTrial(string storedTier)
    {
        var element = Serialize(new TenantConfiguration { PlanTier = storedTier });

        Assert.Equal("pro", element.GetProperty("edition").GetString());
        Assert.False(element.GetProperty("isTrial").GetBoolean());
        Assert.False(element.GetProperty("trialAvailable").GetBoolean());
        Assert.Equal(365, element.GetProperty("entitlements").GetProperty("retentionCapDays").GetInt32());
        Assert.Equal(150, element.GetProperty("entitlements").GetProperty("userRateLimitPerMinute").GetInt32());
        Assert.True(element.GetProperty("entitlements").GetProperty("delegatedAdminAllowed").GetBoolean());
    }

    [Fact]
    public void Payload_ActiveTrial_IsTrialWithExpiry()
    {
        var expiry = Now.AddDays(10);
        var element = Serialize(new TenantConfiguration { TrialExpiresUtc = expiry, TrialConsumed = true });

        Assert.Equal("pro", element.GetProperty("edition").GetString());
        Assert.Equal("trial", element.GetProperty("editionSource").GetString());
        Assert.True(element.GetProperty("isTrial").GetBoolean());
        Assert.False(element.GetProperty("trialAvailable").GetBoolean());
        Assert.Equal(expiry, element.GetProperty("trialExpiresUtc").GetDateTime());
    }

    [Fact]
    public void Payload_EditionSource_Plan_And_Community()
    {
        Assert.Equal("plan", Serialize(new TenantConfiguration { PlanTier = "pro" }).GetProperty("editionSource").GetString());
        Assert.Equal("community", Serialize(new TenantConfiguration()).GetProperty("editionSource").GetString());
    }

    [Fact]
    public void Payload_ManagedByProTenant_IsProViaMsp_WithoutDelegationRight_NoTrialCta()
    {
        // The projection (set by the configuration loader) turns a Community tenant into "Pro (MSP)":
        // Pro entitlements minus delegation, no trial CTA, never "isTrial", no expiry key — and the
        // managing tenant's id itself is NOT part of this member-readable payload.
        var element = Serialize(new TenantConfiguration
        {
            PlanTier = "community",
            ManagedByProTenantId = "11111111-1111-1111-1111-111111111111",
        });

        Assert.Equal("pro", element.GetProperty("edition").GetString());
        Assert.Equal("msp", element.GetProperty("editionSource").GetString());
        Assert.False(element.GetProperty("isTrial").GetBoolean());
        Assert.False(element.GetProperty("trialAvailable").GetBoolean());
        Assert.False(element.TryGetProperty("trialExpiresUtc", out _));
        Assert.True(element.GetProperty("bootstrapTokenEnabled").GetBoolean());
        var entitlements = element.GetProperty("entitlements");
        Assert.Equal(365, entitlements.GetProperty("retentionCapDays").GetInt32());
        Assert.False(entitlements.GetProperty("delegatedAdminAllowed").GetBoolean());
        Assert.Equal(0, entitlements.GetProperty("maxDelegatedTenants").GetInt32());
        Assert.Equal("pro", entitlements.GetProperty("mcpUsagePlan").GetString());
        Assert.DoesNotContain("11111111-1111-1111-1111-111111111111", element.GetRawText());
    }

    [Fact]
    public void Payload_ManagedTenant_ThatIsProItself_ShowsMsp_KeepsDelegationRight()
    {
        var element = Serialize(new TenantConfiguration
        {
            PlanTier = "pro",
            ManagedByProTenantId = "11111111-1111-1111-1111-111111111111",
        });

        Assert.Equal("msp", element.GetProperty("editionSource").GetString());
        Assert.True(element.GetProperty("entitlements").GetProperty("delegatedAdminAllowed").GetBoolean());
        Assert.Equal(2, element.GetProperty("entitlements").GetProperty("maxDelegatedTenants").GetInt32());
    }

    [Fact]
    public void Payload_ExpiredTrial_DegradesToCommunity_NoTrialAvailable()
    {
        var element = Serialize(new TenantConfiguration { TrialExpiresUtc = Now.AddDays(-1), TrialConsumed = true });

        Assert.Equal("community", element.GetProperty("edition").GetString());
        Assert.False(element.GetProperty("isTrial").GetBoolean());
        Assert.False(element.GetProperty("trialAvailable").GetBoolean(), "consumed trial must not be offered again");
    }

    // ── contactEmailSet (drives the Pro-requires-contact trial gate + banner) ──

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("it-ops@contoso.com", true)]
    public void Payload_ContactEmailSet_ReflectsWhetherAnAddressIsStored(string? stored, bool expected)
    {
        var element = Serialize(new TenantConfiguration { ContactEmail = stored });

        Assert.Equal(expected, element.GetProperty("contactEmailSet").GetBoolean());
    }

    [Fact]
    public void Payload_ContactEmailSet_NeverLeaksTheAddress()
    {
        var json = TestWire.Serialize(GetTenantFeatureFlagsFunction.BuildPayload(
            new TenantConfiguration { ContactEmail = "secret-contact@contoso.com" }, Now));

        Assert.DoesNotContain("secret-contact", json);
    }

    // ── companyNameSet (second half of the Pro contact-profile gate) ──

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("Contoso Ltd.", true)]
    public void Payload_CompanyNameSet_ReflectsWhetherANameIsStored(string? stored, bool expected)
    {
        var element = Serialize(new TenantConfiguration { CompanyName = stored });

        Assert.Equal(expected, element.GetProperty("companyNameSet").GetBoolean());
    }

    [Fact]
    public void Payload_CompanyNameSet_NeverLeaksTheName()
    {
        var json = TestWire.Serialize(GetTenantFeatureFlagsFunction.BuildPayload(
            new TenantConfiguration { CompanyName = "Secret Holdings" }, Now));

        Assert.DoesNotContain("Secret Holdings", json);
    }

    // ── peer benchmark visibility ──

    [Theory]
    [InlineData(false, false, false, false)] // switch off, member: hidden
    [InlineData(true, false, false, true)]   // switch on: every member
    [InlineData(false, true, false, true)]   // a Global Admin sees it before the switch
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, false)]   // an excluded tenant: hidden although the switch is on
    [InlineData(false, true, true, false)]   // … and from Global Admins too
    [InlineData(true, true, true, false)]
    public void Payload_PeerBenchmarkVisible_FollowsSwitchRoleAndExclusion(bool switchOn, bool globalAdmin, bool excluded, bool expected)
    {
        var config = TenantConfiguration.CreateDefault("t");
        config.PeerBenchmarkExcluded = excluded;

        var payload = GetTenantFeatureFlagsFunction.BuildPayload(config, Now, peerBenchmarkSwitchOn: switchOn, callerIsGlobalAdmin: globalAdmin);

        Assert.Equal(expected, payload.PeerBenchmarkVisible);
    }

    [Theory]
    [InlineData(false, false)]   // view only changes nothing about who sees the comparison
    [InlineData(true, true)]
    public void Payload_PeerBenchmarkVisible_ViewOnlyTenantSeesItsComparison(bool switchOn, bool expected)
    {
        var config = TenantConfiguration.CreateDefault("t");
        config.PeerBenchmarkViewOnly = true;

        var payload = GetTenantFeatureFlagsFunction.BuildPayload(config, Now, peerBenchmarkSwitchOn: switchOn, callerIsGlobalAdmin: false);

        Assert.Equal(expected, payload.PeerBenchmarkVisible);
    }

    // ── setup guide ──

    [Fact]
    public void Payload_SetupGuide_NewTenantHasEveryStepOpen()
    {
        var payload = GetTenantFeatureFlagsFunction.BuildPayload(TenantConfiguration.CreateDefault("t"), Now, hasEnrollmentSessions: false);

        Assert.False(payload.SetupGuideSettingsDone);
        Assert.False(payload.SetupGuideHardwareDone);
        Assert.False(payload.SetupGuideDismissed);
        Assert.False(payload.HasEnrollmentSessions);
    }

    [Fact]
    public void Payload_SetupGuide_ReflectsMarkersAndDismissal()
    {
        var config = TenantConfiguration.CreateDefault("t");
        config.SetupGuideSettingsReviewedAt = Now;
        config.SetupGuideHardwareReviewedAt = Now;
        config.SetupGuideDismissedAt = Now;
        config.SetupGuideDismissedBy = "admin@contoso.com";

        var payload = GetTenantFeatureFlagsFunction.BuildPayload(config, Now);

        Assert.True(payload.SetupGuideSettingsDone);
        Assert.True(payload.SetupGuideHardwareDone);
        Assert.True(payload.SetupGuideDismissed);
    }

    [Fact]
    public void Payload_SetupGuide_UnknownEnrollmentHistoryIsOmitted()
    {
        var element = Serialize(TenantConfiguration.CreateDefault("t"));

        Assert.False(element.TryGetProperty("hasEnrollmentSessions", out _));
    }

    [Fact]
    public void Payload_SetupGuide_NeverLeaksWhoDismissedIt()
    {
        var config = TenantConfiguration.CreateDefault("t");
        config.SetupGuideDismissedAt = Now;
        config.SetupGuideDismissedBy = "hidden.admin@contoso.com";

        var json = TestWire.Serialize(GetTenantFeatureFlagsFunction.BuildPayload(config, Now));

        Assert.DoesNotContain("hidden.admin", json);
    }
}
