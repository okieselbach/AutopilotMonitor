using System.Text.Json;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The tenant editor's domain list: the sign-up domain, the domains of portal users' sign-in names and the Autopilot
/// profile domains its devices reported, each asked of Microsoft Entra, the onmicrosoft.com ones first.
/// </summary>
public class TenantDomainListServiceTests
{
    private const string TenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string OtherTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e";

    // ---- The Autopilot profile record --------------------------------------------------------------

    // The registry value the agent forwards as PolicyJsonCache: indented, CRLF, the AAD server data a JSON string inside.
    private static string PolicyCache(string? topDomain, string zeroTouchDomain)
    {
        var serverData = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["ZeroTouchConfig"] = new Dictionary<string, object>
            {
                ["CloudAssignedTenantDomain"] = zeroTouchDomain, ["CloudAssignedTenantUpn"] = "", ["ForcedEnrollment"] = 1,
            },
        });
        var policy = new Dictionary<string, object>();
        if (topDomain != null)
            policy["CloudAssignedTenantDomain"] = topDomain;
        policy["CloudAssignedTenantId"] = TenantId;
        policy["CloudAssignedAadServerData"] = serverData;
        return JsonSerializer.Serialize(policy, new JsonSerializerOptions { WriteIndented = true }).Replace("\n", "\r\n");
    }

    // What UpsertDeviceSnapshotAsync stores: the event data serialized as it arrived.
    private static string Record(string? policyCache, Dictionary<string, object>? diagnosticsRegistry = null)
    {
        var data = new Dictionary<string, object> { ["ProfileAvailable"] = "1", ["enrollmentType"] = "v1" };
        if (policyCache != null)
            data["PolicyJsonCache"] = policyCache;
        if (diagnosticsRegistry != null)
            data["diagnosticsRegistry"] = diagnosticsRegistry;
        return JsonSerializer.Serialize(data);
    }

    private static Dictionary<string, object> Registry(string domain) => new()
    {
        ["IsAutoPilotDisabled"] = "0", ["CloudAssignedTenantDomain"] = domain, ["CloudAssignedTenantId"] = TenantId,
    };

    [Fact]
    public void A_record_with_the_diagnostics_key_gives_its_domain()
        => Assert.Equal("contoso.onmicrosoft.com",
            AutopilotProfileTenantDomain.Read(Record(PolicyCache("contoso.onmicrosoft.com", "contoso.onmicrosoft.com"), Registry("contoso.onmicrosoft.com"))));

    [Fact]
    public void An_older_record_gives_the_domain_of_its_policy_cache()
        => Assert.Equal("contoso.com", AutopilotProfileTenantDomain.Read(Record(PolicyCache("contoso.com", "contoso.com"))));

    [Fact]
    public void A_policy_cache_without_the_domain_at_its_top_gives_the_zero_touch_domain()
        => Assert.Equal("contoso.com", AutopilotProfileTenantDomain.Read(Record(PolicyCache(null, "contoso.com"))));

    public static TheoryData<string?> RecordsWithoutADomain() => new()
    {
        null,
        "",
        "{}",
        "[]",
        "not json",
        // No profile downloaded: every location empty.
        Record(PolicyCache(null, ""), Registry("")),
        Record(policyCache: null, Registry(" ")),
        Record("not json either"),
        Record("{\"CloudAssignedAadServerData\":\"not json\"}"),
        Record("{\"CloudAssignedAadServerData\":\"{\\\"ZeroTouchConfig\\\":\\\"text\\\"}\"}"),
    };

    [Theory]
    [MemberData(nameof(RecordsWithoutADomain))]
    public void A_record_without_a_readable_domain_gives_none(string? record)
        => Assert.Null(AutopilotProfileTenantDomain.Read(record));

    // ---- The list ---------------------------------------------------------------------------------

    private sealed class Sources
    {
        public string? SignUpDomain { get; init; }
        public List<string> SignIns { get; init; } = new();
        public List<string> Members { get; init; } = new();
        public List<string> DeviceDomains { get; init; } = new();
        public int RecordsRead { get; init; }
        public bool Capped { get; init; }
    }

    private static TenantDomainListService Service(Sources sources, StubEntraDomainOwnerLookup entra)
    {
        var configs = new Mock<TenantConfigurationService>(
            Mock.Of<IConfigRepository>(), Mock.Of<ILogger<TenantConfigurationService>>(), Mock.Of<IMemoryCache>())
        { CallBase = false };
        configs.Setup(c => c.GetConfigurationIfExistsAsync(TenantId))
            .ReturnsAsync(sources.SignUpDomain == null ? null : new TenantConfiguration { TenantId = TenantId, DomainName = sources.SignUpDomain });

        var metrics = new Mock<IMetricsRepository>();
        metrics.Setup(m => m.GetSignInUpnsAsync(TenantId)).ReturnsAsync(sources.SignIns);
        var admins = new Mock<IAdminRepository>();
        admins.Setup(a => a.GetTenantMembersAsync(TenantId))
            .ReturnsAsync(sources.Members.Select(upn => new TenantMember { TenantId = TenantId, Upn = upn }).ToList());
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(s => s.GetAutopilotProfileTenantDomainsAsync(TenantId, TenantDomainListService.MaxDeviceRecords, It.IsAny<CancellationToken>()))
            .ReturnsAsync((sources.DeviceDomains, sources.RecordsRead, sources.Capped));

        return new TenantDomainListService(configs.Object, metrics.Object, admins.Object, sessions.Object, entra);
    }

    private static (string Domain, string Sources, string Entra) Row(TenantDomainItem item)
        => (item.Domain, string.Join(",", item.Sources), item.Entra);

    [Fact]
    public async Task Every_source_counts_once_per_domain_and_the_onmicrosoft_domain_leads()
    {
        var entra = new StubEntraDomainOwnerLookup()
            .Owns("contoso.com", TenantId)
            .Owns("contoso.onmicrosoft.com", TenantId)
            .Owns("eu.contoso.com", TenantId);
        var sut = Service(new Sources
        {
            SignUpDomain = "Contoso.com",
            SignIns = { "alice@contoso.com", "bob@eu.contoso.com" },
            Members = { "carol@contoso.com", "admin@contoso.onmicrosoft.com" },
            DeviceDomains = { "contoso.onmicrosoft.com", "Contoso.com" },
            RecordsRead = 12,
        }, entra);

        var result = await sut.GetAsync(TenantId.ToUpperInvariant());

        Assert.Equal(TenantId, result.TenantId);
        Assert.Equal(
            new[]
            {
                ("contoso.onmicrosoft.com", "portal_user,autopilot_profile", "this_tenant"),
                ("contoso.com", "sign_up,portal_user,autopilot_profile", "this_tenant"),
                ("eu.contoso.com", "portal_user", "this_tenant"),
            },
            result.Domains.Select(Row));
        Assert.Equal(12, result.DeviceRecordsRead);
        Assert.False(result.DeviceRecordsCapped);
        // Each domain is asked once, as a bare domain.
        Assert.Equal(new[] { "contoso.com", "contoso.onmicrosoft.com", "eu.contoso.com" }, entra.Asked.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_domain_Entra_denies_to_the_tenant_comes_last_and_one_without_answer_stays_in_place()
    {
        var entra = new StubEntraDomainOwnerLookup()
            .Owns("contoso.com", TenantId)
            .Owns("a-fabrikam.onmicrosoft.com", OtherTenantId)
            .Unanswered("b-contoso.onmicrosoft.com");
        var sut = Service(new Sources
        {
            SignIns = { "alice@contoso.com", "old@a-fabrikam.onmicrosoft.com", "gone@retired.example", "x@b-contoso.onmicrosoft.com" },
        }, entra);

        var result = await sut.GetAsync(TenantId);

        Assert.Equal(
            new[]
            {
                ("b-contoso.onmicrosoft.com", "portal_user", "no_answer"),
                ("contoso.com", "portal_user", "this_tenant"),
                ("a-fabrikam.onmicrosoft.com", "portal_user", "other_tenant"),
                ("retired.example", "portal_user", "no_tenant"),
            },
            result.Domains.Select(Row));
    }

    [Fact]
    public async Task Names_that_are_no_DNS_domain_are_left_out_and_never_asked()
    {
        var entra = new StubEntraDomainOwnerLookup();
        var sut = Service(new Sources
        {
            SignUpDomain = "",
            SignIns = { "no-domain", "jane@common" },
            Members = { "jane@partner.example/../common" },
            DeviceDomains = { "not a domain" },
            RecordsRead = 2000,
            Capped = true,
        }, entra);

        var result = await sut.GetAsync(TenantId);

        Assert.Empty(result.Domains);
        Assert.Empty(entra.Asked);
        Assert.Equal(2000, result.DeviceRecordsRead);
        Assert.True(result.DeviceRecordsCapped);
    }

    [Fact]
    public async Task A_tenant_without_configuration_still_lists_what_its_users_and_devices_show()
    {
        var entra = new StubEntraDomainOwnerLookup().Owns("contoso.onmicrosoft.com", TenantId);
        var sut = Service(new Sources { DeviceDomains = { "contoso.onmicrosoft.com" }, RecordsRead = 1 }, entra);

        var result = await sut.GetAsync(TenantId);

        Assert.Equal(new[] { ("contoso.onmicrosoft.com", "autopilot_profile", "this_tenant") }, result.Domains.Select(Row));
    }
}
