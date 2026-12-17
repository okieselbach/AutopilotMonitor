using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared.Models;
using Azure.Data.Tables;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Store↔Map roundtrip for the tenant-config table serialization, focused on the plan/trial
/// fields (project rule "table-serialization": every model field must appear in BOTH
/// ConvertToTenantTableEntity and ConvertFromTenantTableEntity). Includes legacy-row shapes
/// (rows written before the trial columns existed) which must map to safe defaults.
/// </summary>
public class TenantConfigTableSerializationTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public void Roundtrip_PlanAndTrialFields_SurviveStoreAndMap()
    {
        var expires = new DateTime(2026, 8, 6, 10, 30, 0, DateTimeKind.Utc);
        var started = new DateTime(2026, 7, 7, 10, 30, 0, DateTimeKind.Utc);
        var downgraded = new DateTime(2026, 8, 10, 8, 0, 0, DateTimeKind.Utc);
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            PlanTier = "enterprise",
            TrialExpiresUtc = expires,
            TrialStartedUtc = started,
            TrialConsumed = true,
            TrialGrantedBy = "alice@contoso.com",
            ProDowngradedUtc = downgraded
        };

        var entity = TableConfigRepository.ConvertToTenantTableEntity(config);
        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Equal("enterprise", mapped.PlanTier);
        Assert.Equal(expires, mapped.TrialExpiresUtc);
        Assert.Equal(started, mapped.TrialStartedUtc);
        Assert.True(mapped.TrialConsumed);
        Assert.Equal("alice@contoso.com", mapped.TrialGrantedBy);
        Assert.Equal(downgraded, mapped.ProDowngradedUtc);
    }

    [Fact]
    public void Roundtrip_PeerBenchmarkExclusion_SurvivesStoreAndMap()
    {
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            PeerBenchmarkExcluded = true,
            PeerBenchmarkExcludedReason = "contract clause, ticket 4711",
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.True(mapped.PeerBenchmarkExcluded);
        Assert.False(mapped.PeerBenchmarkViewOnly);
        Assert.Equal("contract clause, ticket 4711", mapped.PeerBenchmarkExcludedReason);
    }

    [Fact]
    public void Roundtrip_PeerBenchmarkViewOnly_SurvivesStoreAndMap()
    {
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            PeerBenchmarkViewOnly = true,
            PeerBenchmarkExcludedReason = "demo tenant",
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.True(mapped.PeerBenchmarkViewOnly);
        Assert.False(mapped.PeerBenchmarkExcluded);
        Assert.Equal("demo tenant", mapped.PeerBenchmarkExcludedReason);
    }

    [Fact]
    public void Map_LegacyRow_WithoutPeerBenchmarkColumns_IsNotExcluded()
    {
        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(new TableEntity(TenantId, "config"));

        Assert.False(mapped.PeerBenchmarkExcluded);
        Assert.False(mapped.PeerBenchmarkViewOnly);
        Assert.Null(mapped.PeerBenchmarkExcludedReason);
    }

    [Fact]
    public void Roundtrip_PeerBenchmarkSwitch_SurvivesStoreAndMap()
    {
        var mapped = TableConfigRepository.ConvertFromAdminTableEntity(
            TableConfigRepository.ConvertToAdminTableEntity(new AdminConfiguration { PeerBenchmarkVisibleToTenants = true }));
        // A row stored before the column existed keeps the benchmark hidden from tenants.
        var legacyRow = TableConfigRepository.ConvertToAdminTableEntity(new AdminConfiguration { PeerBenchmarkVisibleToTenants = true });
        Assert.True(legacyRow.Remove("PeerBenchmarkVisibleToTenants"));
        var legacy = TableConfigRepository.ConvertFromAdminTableEntity(legacyRow);

        Assert.True(mapped.PeerBenchmarkVisibleToTenants);
        Assert.False(legacy.PeerBenchmarkVisibleToTenants);
    }

    [Fact]
    public void Roundtrip_NoTrial_NullsStayNull()
    {
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com"
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Null(mapped.TrialExpiresUtc);
        Assert.Null(mapped.TrialStartedUtc);
        Assert.False(mapped.TrialConsumed);
        Assert.Null(mapped.TrialGrantedBy);
        Assert.Null(mapped.ProDowngradedUtc);
    }

    [Fact]
    public void Map_LegacyRow_WithoutTrialColumns_DefaultsSafely()
    {
        // A row written before the trial fields existed: no Trial* columns at all, legacy tier.
        var entity = new TableEntity(TenantId, "config")
        {
            { "DomainName", "fabrikam.com" },
            { "PlanTier", "pro" }
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Equal("pro", mapped.PlanTier); // legacy value preserved (resolves to Community at read time)
        Assert.Null(mapped.TrialExpiresUtc);
        Assert.False(mapped.TrialConsumed);
        Assert.Null(mapped.TrialGrantedBy);
        Assert.Null(mapped.ProDowngradedUtc); // pre-grace row: no anchor, no grace
    }

    [Fact]
    public void Map_LegacyRow_WithoutPlanTier_DefaultsToFree()
    {
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };
        Assert.Equal("free", TableConfigRepository.ConvertFromTenantTableEntity(entity).PlanTier);
    }

    [Fact]
    public void Roundtrip_SessionGraceAndAbsoluteCapOverrides_SurviveStoreAndMap()
    {
        // These feed EnrollmentTimeoutClassifier via MaintenanceService — a tenant override that
        // doesn't roundtrip means the sweep silently falls back to auto-derive/defaults.
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            SessionGraceHours = 72,
            AbsoluteMaxSessionHours = 36
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(72, mapped.SessionGraceHours);
        Assert.Equal(36, mapped.AbsoluteMaxSessionHours);
    }

    [Fact]
    public void Map_LegacyRow_WithoutTimeoutColumns_DefaultsToAutoDerive()
    {
        // A row written before the reclassification columns existed: grace reads back as 0
        // (auto-derive) and the absolute-cap override stays null (agent default 48h applies).
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Equal(0, mapped.SessionGraceHours);
        Assert.Null(mapped.AbsoluteMaxSessionHours);
    }

    [Fact]
    public void Roundtrip_EnableDoGroupIdAutoSet_SurvivesStoreAndMap()
    {
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            EnableDoGroupIdAutoSet = true
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.True(mapped.EnableDoGroupIdAutoSet);
    }

    [Fact]
    public void Map_LegacyRow_WithoutDoGroupIdColumn_ReadsNull()
    {
        // null = "not set" → GetAgentConfigFunction serves the agent default (false).
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };
        Assert.Null(TableConfigRepository.ConvertFromTenantTableEntity(entity).EnableDoGroupIdAutoSet);
    }

    [Fact]
    public void Roundtrip_NotificationChannelsJson_SurvivesStoreAndMap()
    {
        var channelsJson = "[{\"id\":\"ch-1\",\"name\":\"Service Desk\",\"providerType\":20,\"url\":\"https://desk.example/hook\",\"enabled\":true,\"notifyOnFailure\":true}]";
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            NotificationChannelsJson = channelsJson
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(channelsJson, mapped.NotificationChannelsJson);
    }

    [Fact]
    public void Map_LegacyRow_WithoutChannelsColumn_ReadsNull()
    {
        // Pre-channels row: the column is absent — GetNotificationChannels() then synthesizes
        // from the legacy single-webhook fields.
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };
        Assert.Null(TableConfigRepository.ConvertFromTenantTableEntity(entity).NotificationChannelsJson);
    }

    [Fact]
    public void Roundtrip_AppRegHomingFields_SurviveStoreAndMap()
    {
        var since = new DateTime(2026, 7, 31, 9, 0, 0, DateTimeKind.Utc);
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            HomedAppClientId = "886ab5e2-6144-442c-80cc-9b28e0667731",
            LastAuthClientId = "886ab5e2-6144-442c-80cc-9b28e0667731",
            LastAuthClientIdSince = since
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal("886ab5e2-6144-442c-80cc-9b28e0667731", mapped.HomedAppClientId);
        Assert.Equal("886ab5e2-6144-442c-80cc-9b28e0667731", mapped.LastAuthClientId);
        Assert.Equal(since, mapped.LastAuthClientIdSince);
    }

    [Fact]
    public void Map_LegacyRow_WithoutAppRegHomingColumns_ReadsNull()
    {
        // Every tenant row pre-dating the C4A8 app-reg move lacks these columns; null
        // HomedAppClientId is the invariant for "homed on the legacy app registration".
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Null(mapped.HomedAppClientId);
        Assert.Null(mapped.LastAuthClientId);
        Assert.Null(mapped.LastAuthClientIdSince);
    }

    [Fact]
    public void Roundtrip_TenantRegionFields_SurviveStoreAndMap()
    {
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            TenantRegionScope = "NA",
            TenantRegionSubScope = "GCC"
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal("NA", mapped.TenantRegionScope);
        Assert.Equal("GCC", mapped.TenantRegionSubScope);
    }

    [Fact]
    public void Map_LegacyRow_WithoutTenantRegionColumns_ReadsNull()
    {
        // Every row written before the region existed lacks both columns: null = not looked up yet.
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Null(mapped.TenantRegionScope);
        Assert.Null(mapped.TenantRegionSubScope);
    }

    [Fact]
    public void Roundtrip_EntraTenantNotFoundSince_SurvivesStoreAndMap()
    {
        var since = new DateTime(2026, 11, 30, 14, 7, 1, DateTimeKind.Utc);
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            EntraTenantNotFoundSince = since
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(since, mapped.EntraTenantNotFoundSince);
    }

    [Fact]
    public void Map_LegacyRow_WithoutEntraTenantNotFoundColumn_ReadsNull()
    {
        // Every row written before the mark existed lacks the column: null = Entra knows the tenant.
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Null(mapped.EntraTenantNotFoundSince);
    }

    [Fact]
    public void Roundtrip_GraphAccessFields_SurviveStoreAndMap()
    {
        var since = new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            GraphAccessRejectedSince = since,
            GraphAccessRejectedCode = "AADSTS7000229",
            GraphAccessRejectionConfirmedAt = since.AddMinutes(20),
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(since, mapped.GraphAccessRejectedSince);
        Assert.Equal("AADSTS7000229", mapped.GraphAccessRejectedCode);
        Assert.Equal(since.AddMinutes(20), mapped.GraphAccessRejectionConfirmedAt);
    }

    [Fact]
    public void Map_LegacyRow_WithoutGraphAccessColumns_ReadsNull()
    {
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(entity);

        Assert.Null(mapped.GraphAccessRejectedSince);
        Assert.Null(mapped.GraphAccessRejectedCode);
        Assert.Null(mapped.GraphAccessRejectionConfirmedAt);
        Assert.Null(mapped.IntuneDeviceBindingPermissionMissingSince);
        Assert.Null(mapped.CloudPcPermissionMissingConfirmedAt);
        Assert.Null(mapped.SetupGuideSettingsReviewedAt);
        Assert.Null(mapped.SetupGuideHardwareReviewedAt);
        Assert.Null(mapped.SetupGuideDismissedAt);
        Assert.Null(mapped.SetupGuideDismissedBy);
    }

    [Fact]
    public void Roundtrip_SetupGuideFields_SurviveStoreAndMap()
    {
        var at = new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc);
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            SetupGuideSettingsReviewedAt = at,
            SetupGuideHardwareReviewedAt = at.AddMinutes(2),
            SetupGuideDismissedAt = at.AddDays(1),
            SetupGuideDismissedBy = "admin@contoso.com",
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(at, mapped.SetupGuideSettingsReviewedAt);
        Assert.Equal(at.AddMinutes(2), mapped.SetupGuideHardwareReviewedAt);
        Assert.Equal(at.AddDays(1), mapped.SetupGuideDismissedAt);
        Assert.Equal("admin@contoso.com", mapped.SetupGuideDismissedBy);
    }

    [Fact]
    public void Roundtrip_AddOnPermissionFields_SurviveStoreAndMap()
    {
        var since = new DateTime(2026, 11, 4, 8, 0, 0, DateTimeKind.Utc);
        var config = new TenantConfiguration
        {
            TenantId = TenantId,
            DomainName = "contoso.com",
            UpdatedBy = "admin@contoso.com",
            IntuneDeviceBindingPermissionMissingSince = since,
            IntuneDeviceBindingPermissionMissingConfirmedAt = since.AddMinutes(15),
            CloudPcPermissionMissingSince = since.AddHours(1),
            CloudPcPermissionMissingConfirmedAt = since.AddHours(2),
        };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(
            TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(since, mapped.IntuneDeviceBindingPermissionMissingSince);
        Assert.Equal(since.AddMinutes(15), mapped.IntuneDeviceBindingPermissionMissingConfirmedAt);
        Assert.Equal(since.AddHours(1), mapped.CloudPcPermissionMissingSince);
        Assert.Equal(since.AddHours(2), mapped.CloudPcPermissionMissingConfirmedAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(20)]
    public void Roundtrip_MaxDelegatedTenantsOverride_SurvivesStoreAndMap(int? overrideLimit)
    {
        var config = new TenantConfiguration { TenantId = TenantId, DomainName = "contoso.com", UpdatedBy = "ga@operator.example", MaxDelegatedTenantsOverride = overrideLimit };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(overrideLimit, mapped.MaxDelegatedTenantsOverride);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Roundtrip_PayingCustomer_SurvivesStoreAndMap(bool paying)
    {
        var config = new TenantConfiguration { TenantId = TenantId, DomainName = "contoso.com", UpdatedBy = "ga@operator.example", PayingCustomer = paying };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(paying, mapped.PayingCustomer);
    }

    [Fact]
    public void Map_LegacyRow_WithoutPayingCustomerColumn_ReadsFalse()
    {
        var entity = new TableEntity(TenantId, "config") { { "DomainName", "fabrikam.com" } };

        Assert.False(TableConfigRepository.ConvertFromTenantTableEntity(entity).PayingCustomer);
    }

    [Fact]
    public void ManagedByProTenantId_IsNeverStored_AndNeverMapped()
    {
        // Read-time projection (conferred Pro): a value set on the model must not reach the table —
        // otherwise a stale column could keep a tenant Pro after its delegation ended.
        var config = new TenantConfiguration
        {
            TenantId = TenantId, DomainName = "contoso.com", UpdatedBy = "ga@operator.example",
            ManagedByProTenantId = "11111111-1111-1111-1111-111111111111",
        };

        var entity = TableConfigRepository.ConvertToTenantTableEntity(config);

        Assert.False(entity.ContainsKey("ManagedByProTenantId"));
        Assert.Null(TableConfigRepository.ConvertFromTenantTableEntity(entity).ManagedByProTenantId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("msp")]
    public void Roundtrip_McpUsagePlanOverride_SurvivesStoreAndMap(string? planOverride)
    {
        var config = new TenantConfiguration { TenantId = TenantId, DomainName = "contoso.com", UpdatedBy = "ga@operator.example", McpUsagePlanOverride = planOverride };

        var mapped = TableConfigRepository.ConvertFromTenantTableEntity(TableConfigRepository.ConvertToTenantTableEntity(config));

        Assert.Equal(planOverride, mapped.McpUsagePlanOverride);
    }
}
