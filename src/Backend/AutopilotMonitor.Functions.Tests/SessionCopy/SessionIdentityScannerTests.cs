using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// What the copy treats as an identity: an address only in an address field, the agent's build hash is no certificate,
/// Windows' own accounts and Microsoft's domains are nobody's, and a "word\word" pair names a NetBIOS domain only next
/// to a known person.
/// </summary>
public class SessionIdentityScannerTests
{
    private const string NewSession = "7d3c1a52-6b0e-4f6f-9b1e-2f6a7d8e9c01";

    private static List<SessionCopySuggestion> Scan(
        IEnumerable<string> strings,
        string? targetDomain = "tatooine.example",
        bool sameTenant = false,
        string? sourceDomain = null,
        string? deviceName = null,
        string? serial = null,
        IReadOnlyList<(string, string)>? events = null,
        IReadOnlyDictionary<string, string>? overrides = null,
        IReadOnlyList<string>? pool = null,
        string newSession = NewSession,
        string? sourceOrganization = null,
        string? targetOrganization = null,
        string? autopilotDeviceId = null)
        => SessionIdentityScanner.Scan(new SessionIdentityScanInput
        {
            NewSessionId = newSession,
            SameTenant = sameTenant,
            SourceDomain = sourceDomain,
            TargetDomain = targetDomain,
            SourceOrganizationName = sourceOrganization,
            TargetOrganizationName = targetOrganization,
            NamePool = pool ?? SessionIdentityScanner.BuiltInNamePool,
            DeviceName = deviceName,
            SerialNumber = serial,
            AutopilotDeviceId = autopilotDeviceId,
            Strings = strings.ToList(),
            Events = events ?? Array.Empty<(string, string)>(),
            Overrides = overrides ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        });

    private static SessionCopySuggestion? Find(List<SessionCopySuggestion> found, string from)
        => found.FirstOrDefault(s => string.Equals(s.From, from, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void An_address_counts_only_in_an_address_field()
    {
        var found = Scan(new[]
        {
            "{\"outboundIp\":\"52.10.20.30\",\"dns\":\"8.8.8.8\",\"gateway\":\"192.168.1.1\"}",
            "Company Portal 1.104.102.0 installed",
            "Outbound IP 52.10.20.31 reached",
        });

        Assert.Equal("203.0.113.1", Find(found, "52.10.20.30")?.To);
        Assert.Equal("203.0.113.2", Find(found, "52.10.20.31")?.To);
        Assert.Null(Find(found, "1.104.102.0"));
        Assert.Null(Find(found, "8.8.8.8"));
        Assert.Null(Find(found, "192.168.1.1"));
    }

    [Fact]
    public void The_agent_build_hash_is_no_certificate_thumbprint()
    {
        const string thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";
        var found = Scan(new[] { "agent 2.0.1446+89abcdef0123456789abcdef0123456789abcdef", "cert " + thumbprint });

        var suggestion = Find(found, thumbprint);
        Assert.NotNull(suggestion);
        Assert.Equal(SessionCopyReplacementKinds.Thumbprint, suggestion!.Kind);
        Assert.Matches("^[0-9A-F]{40}$", suggestion.To!);
        Assert.Single(found, s => s.Kind == SessionCopyReplacementKinds.Thumbprint);
    }

    [Fact]
    public void A_upn_gets_a_pool_name_at_the_target_domain_and_its_local_part_the_same_name()
    {
        var found = Scan(new[] { @"signed in as \u0022jdoe@contoso.com\u0022", @"C:\Users\jdoe\AppData" });

        var upn = Find(found, "jdoe@contoso.com");
        var person = Find(found, "jdoe");
        Assert.NotNull(upn);
        Assert.NotNull(person);
        Assert.Equal(person!.To + "@tatooine.example", upn!.To);
        Assert.Contains(person.To!, SessionIdentityScanner.BuiltInNamePool);
        Assert.Equal("tatooine.example", Find(found, "contoso.com")?.To);
    }

    [Fact]
    public void Microsoft_domains_and_windows_accounts_are_nobody()
    {
        var found = Scan(new[]
        {
            "admin@login.microsoftonline.com", "support@microsoft.com",
            @"C:\Users\defaultuser0\AppData", @"C:\Users\Public\Desktop", @"C:\Users\WDAGUtilityAccount\x",
        });

        Assert.Empty(found);
    }

    [Fact]
    public void A_netbios_domain_counts_only_next_to_a_known_person()
    {
        var found = Scan(new[]
        {
            @"C:\Users\jdoe\Documents",
            @"CONTOSO\jdoe logged on",
            @"HKLM\SOFTWARE\Policies",
            @"FABRIKAM\unknownperson",
        });

        Assert.Equal("TATOOINE", Find(found, "CONTOSO")?.To);
        Assert.Null(Find(found, "FABRIKAM"));
        Assert.Null(Find(found, "HKLM"));
    }

    [Fact]
    public void Local_admin_names_and_the_laps_account_are_people()
    {
        var data = "{\"checks\":{\"unexpected_accounts\":[\"DEVICE\\\\fabadmin\"]},\"logged_in_local_accounts\":[\"kiosk\"],"
                   + "\"windows_laps\":{\"account_name\":\"cxlaps\"}}";
        var found = Scan(Array.Empty<string>(), events: new[] { ("local_admin_analysis", data) });

        Assert.NotNull(Find(found, "fabadmin"));
        Assert.NotNull(Find(found, "cxlaps"));
        Assert.Null(Find(found, "kiosk"));
    }

    [Fact]
    public void The_autopilot_profile_gives_the_tenant_domain_and_the_device_name_template()
    {
        var data = "{\"CloudAssignedTenantDomain\":\"contoso.onmicrosoft.com\",\"CloudAssignedDeviceName\":\"CX-%SERIAL%\"}";
        var found = Scan(Array.Empty<string>(), events: new[] { ("autopilot_profile", data) });

        Assert.Equal("DESKTOP-%SERIAL%", Find(found, "CX-%SERIAL%")?.To);
        var domain = Find(found, "contoso.onmicrosoft.com");
        Assert.NotNull(domain);
        Assert.Null(domain!.To); // the target is not known by an onmicrosoft.com domain: unresolved
    }

    [Fact]
    public void An_onmicrosoft_domain_resolves_when_the_target_is_known_by_one_or_the_caller_names_one()
    {
        var text = new[] { "tenant contoso.onmicrosoft.com" };

        Assert.Equal("tatooine.onmicrosoft.com",
            Find(Scan(text, targetDomain: "tatooine.onmicrosoft.com"), "contoso.onmicrosoft.com")?.To);

        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["contoso.com"] = "fabrikam.example" };
        var found = Scan(new[] { "jdoe@contoso.com" }, overrides: overrides);
        Assert.EndsWith("@fabrikam.example", Find(found, "jdoe@contoso.com")!.To);
    }

    [Fact]
    public void Within_one_tenant_domains_stay_and_people_still_get_pool_names()
    {
        var found = Scan(new[] { "jdoe@contoso.com", @"CONTOSO\jdoe" }, sameTenant: true, sourceDomain: "contoso.com");

        Assert.Null(Find(found, "contoso.com"));
        Assert.Null(Find(found, "CONTOSO"));
        Assert.EndsWith("@contoso.com", Find(found, "jdoe@contoso.com")!.To);
    }

    [Fact]
    public void Device_serial_and_mac_keep_their_shape()
    {
        var found = Scan(new[] { "adapter AA-BB-CC-DD-EE-FF up" }, deviceName: "CX-LAPTOP-0042", serial: "5CG1234XYZ");

        Assert.Matches("^DESKTOP-[A-Z0-9]{7}$", Find(found, "CX-LAPTOP-0042")!.To!);
        Assert.Matches("^[0-9][A-Z]{2}[0-9]{4}[A-Z]{3}$", Find(found, "5CG1234XYZ")!.To!);
        Assert.Matches("^[0-9A-F][26AE](-[0-9A-F]{2}){5}$", Find(found, "AA-BB-CC-DD-EE-FF")!.To!);
    }

    [Fact]
    public void A_mac_gets_one_new_address_in_every_spelling()
    {
        var found = Scan(new[]
        {
            "{\"adapterName\":\"Ethernet\",\"macAddress\":\"AABBCC00006F\"}",
            "{\"MACAddress\":\"aa:bb:cc:00:00:6f\"}",
            "{\"groupId\":\"00063065-0000-00a8-0101-aabbcc000007\",\"gatewayMac\":\"AA-BB-CC-00-00-07\"}",
        });

        var adapter = Find(found, "AABBCC00006F")!.To!;
        Assert.Matches("^[0-9A-F][26AE][0-9A-F]{10}$", adapter);
        Assert.Equal(adapter.ToLowerInvariant(), Find(found, "aa:bb:cc:00:00:6f")!.To!.Replace(":", string.Empty, StringComparison.Ordinal));
        var gateway = Find(found, "AA-BB-CC-00-00-07")!.To!;
        var inGroupId = Assert.Single(found, s => s.From == "aabbcc000007");
        Assert.Equal(gateway.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant(), inGroupId.To);
    }

    [Theory]
    [InlineData("{\"buildId\":\"AABBCC00006F\"}")]
    [InlineData("{\"interfaceId\":\"{0F0E0D0C-1111-4222-8333-AABBCC00006F}\"}")]
    [InlineData("{\"macAddress\":\"AABBCC00006F01\"}")]
    public void Twelve_hex_digits_are_an_address_only_under_a_mac_key(string text)
    {
        Assert.DoesNotContain(Scan(new[] { text }), s => s.Kind == SessionCopyReplacementKinds.Mac);
    }

    [Theory]
    [InlineData("0123456789")]
    [InlineData("System Serial Number")]
    [InlineData("1234")]
    [InlineData("ABCDEFG")]
    public void A_placeholder_serial_is_not_replaced(string serial)
    {
        Assert.Null(Find(Scan(Array.Empty<string>(), serial: serial), serial));
    }

    [Fact]
    public void Suggestions_derive_from_the_new_session_id_alone()
    {
        var strings = new[] { "jdoe@contoso.com", "asmith@contoso.com", "cert 0123456789ABCDEF0123456789ABCDEF01234567" };
        var reordered = strings.Reverse().ToArray();

        var first = Scan(strings, deviceName: "CX-0042");
        var again = Scan(reordered, deviceName: "CX-0042");
        var other = Scan(strings, deviceName: "CX-0042", newSession: "11111111-2222-4333-8444-555555555555");

        Assert.Equal(first.OrderBy(s => s.From).Select(s => (s.From, s.To)), again.OrderBy(s => s.From).Select(s => (s.From, s.To)));
        Assert.NotEqual(Find(first, "CX-0042")!.To, Find(other, "CX-0042")!.To);
    }

    [Fact]
    public void A_name_pool_of_the_caller_replaces_the_built_in_one_and_overflows_with_a_number()
    {
        var found = Scan(new[] { "anna@contoso.com", "bert@contoso.com", "carl@contoso.com" }, pool: new[] { "x.one", "y.two" });

        var names = found.Where(s => s.Kind == SessionCopyReplacementKinds.Person).Select(s => s.To!).OrderBy(n => n).ToList();
        Assert.Equal(3, names.Count);
        Assert.Contains(names, n => n.EndsWith("2", StringComparison.Ordinal));
        Assert.All(names, n => Assert.True(n.StartsWith("x.one", StringComparison.Ordinal) || n.StartsWith("y.two", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_device_id_under_a_device_key_or_in_a_certificate_subject_gets_a_new_guid()
    {
        const string profileDevice = "6f1c2a3b-4d5e-4f60-8a71-92b3c4d5e6f7";
        const string profileZtd = "11112222-3333-4444-8555-666677778888";
        const string dsregDevice = "3c4d5e6f-7081-4293-a4b5-c6d7e8f90a1b";
        const string certutilSubject = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        const string powershellSubject = "4d5e6f70-8192-43a4-b5c6-d7e8f90a1b2c";
        const string registryDevice = "2b3c4d5e-6f70-4182-93a4-b5c6d7e8f9a0";
        const string column = "5e6f7081-92a3-44b5-86c7-e8f90a1b2c3d";
        // Not the device's: the profile's MDM app id and correlation id, Microsoft's CA, the tenant.
        const string mdmApp = "0000000a-0000-0000-c000-000000000000";
        const string correlation = "c0ffee00-1234-4abc-8def-001122334455";
        const string microsoftCa = "82dbaca4-3e81-46ca-9c73-0950c1eaca97";
        const string tenant = "9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d";

        var found = Scan(new[]
        {
            "{\"PolicyJsonCache\":\"{\\\"AadDeviceId\\\": \\\"" + profileDevice + "\\\", \\\"ZtdRegistrationId\\\": \\\"" + profileZtd
                + "\\\", \\\"CloudAssignedMdmId\\\": \\\"" + mdmApp + "\\\", \\\"AutopilotServiceCorrelationId\\\": \\\"" + correlation + "\\\"}\"}",
            "{\"output\":\"         DeviceId : " + dsregDevice + "\\r\\n         TenantId : " + tenant + "\\r\\n\"}",
            "Subject: CN=" + certutilSubject + "\\r\\nIssuer: DC=net + DC=windows + CN=MS-Organization-Access + OU=" + microsoftCa,
            "{\"output\":\"[{\\\"Subject\\\":  \\\"CN=" + powershellSubject + ", DC=" + tenant + "\\\"}]\"}",
            "    EntDMID    REG_SZ    " + registryDevice,
        }, autopilotDeviceId: column);

        foreach (var id in new[] { profileDevice, profileZtd, dsregDevice, certutilSubject, powershellSubject, registryDevice, column })
        {
            var suggestion = Find(found, id);
            Assert.True(suggestion != null, id);
            Assert.Equal(SessionCopyReplacementKinds.DeviceId, suggestion!.Kind);
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", suggestion.To!);
        }
        foreach (var other in new[] { mdmApp, correlation, microsoftCa, tenant })
            Assert.Null(Find(found, other));
    }

    [Fact]
    public void A_device_id_gets_one_new_guid_in_any_case_and_within_one_tenant_too()
    {
        const string id = "6f1c2a3b-4d5e-4f60-8a71-92b3c4d5e6f7";

        var lower = Find(Scan(new[] { "DeviceId : " + id }, sameTenant: true), id);
        var upper = Find(Scan(new[] { "\"AzureAdDeviceId\":\"{" + id.ToUpperInvariant() + "}\"" }), id);
        var other = Find(Scan(new[] { "DeviceId : " + id }, newSession: "11111111-2222-4333-8444-555555555555"), id);

        Assert.NotNull(lower?.To);
        Assert.Equal(lower!.To, upper?.To);
        Assert.NotEqual(lower.To, other?.To);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-guid")]
    public void An_empty_autopilot_id_is_no_device_id(string value)
    {
        Assert.Empty(Scan(Array.Empty<string>(), autopilotDeviceId: value));
    }

    [Fact]
    public void The_tenant_name_takes_the_target_company_name_and_stays_open_without_one()
    {
        var dsregcmd = new[] { "{\"output\":\"       TenantName : Contoso Base\\r\\n         TenantId : 9a8b7c6d\\r\\n\"}" };

        var named = Find(Scan(dsregcmd, targetOrganization: "Tatooine Demo"), "Contoso Base");
        Assert.Equal((SessionCopyReplacementKinds.TenantName, "Tatooine Demo"), (named?.Kind, named?.To));

        var unnamed = Find(Scan(dsregcmd), "Contoso Base");
        Assert.NotNull(unnamed);
        Assert.Null(unnamed!.To);

        Assert.Null(Find(Scan(dsregcmd, sameTenant: true, targetOrganization: "Tatooine Demo"), "Contoso Base"));
        Assert.Null(Find(Scan(dsregcmd, targetOrganization: "contoso base"), "Contoso Base"));
    }

    [Theory]
    [InlineData("TenantName : Test\r\n")]
    [InlineData("TenantName : contoso.com\r\n")]
    [InlineData("TenantName : \r\n         TenantId : 9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d\r\n")]
    public void A_stopword_a_domain_or_the_next_line_is_no_tenant_name(string text)
    {
        Assert.DoesNotContain(Scan(new[] { text }, targetOrganization: "Tatooine Demo"),
            s => s.Kind == SessionCopyReplacementKinds.TenantName);
    }

    [Fact]
    public void The_source_company_name_counts_where_the_data_carries_it()
    {
        var issuer = new[] { "Issuer: CN=Contoso Issuing CA" };

        var found = Find(Scan(issuer, sourceOrganization: "Contoso", targetOrganization: "Tatooine Demo"), "Contoso");
        Assert.Equal((SessionCopyReplacementKinds.TenantName, "Tatooine Demo"), (found?.Kind, found?.To));
        Assert.Null(Find(Scan(issuer, sourceOrganization: "Fabrikam"), "Fabrikam"));
    }

    [Theory]
    [InlineData("52.10.20.30", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("203.0.113.7", false)]
    [InlineData("239.1.1.1", false)]
    [InlineData("300.1.1.1", false)]
    public void Only_a_globally_routed_address_is_public(string ip, bool expected)
    {
        Assert.Equal(expected, SessionIdentityScanner.IsPublicIpv4(ip));
    }
}
