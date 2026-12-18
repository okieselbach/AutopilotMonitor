using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>One identity the scanner found and what it suggests in its place; a null <see cref="To"/> is unresolved.</summary>
    internal sealed record SessionCopySuggestion(string Kind, string From, string? To);

    /// <summary>What the scanner reads: every string of the copy plus the few structured places it looks into.</summary>
    internal sealed class SessionIdentityScanInput
    {
        public required string NewSessionId { get; init; }

        /// <summary>Source and target are one tenant: its domains and NetBIOS name stay, people still get pool names.</summary>
        public required bool SameTenant { get; init; }

        /// <summary>The domain name the source tenant is known by.</summary>
        public string? SourceDomain { get; init; }

        /// <summary>The domain name the target tenant is known by; the replacement for the source's domains.</summary>
        public string? TargetDomain { get; init; }

        /// <summary>The company name the source tenant gave; its own certificate authority can carry it.</summary>
        public string? SourceOrganizationName { get; init; }

        /// <summary>The company name the target tenant gave; the replacement for the source tenant's names.</summary>
        public string? TargetOrganizationName { get; init; }

        public required IReadOnlyList<string> NamePool { get; init; }
        public string? DeviceName { get; init; }
        public string? SerialNumber { get; init; }

        /// <summary>The Autopilot registration id of the session row (a bare GUID, so no pattern finds it).</summary>
        public string? AutopilotDeviceId { get; init; }

        /// <summary>Every string value and key the copy writes.</summary>
        public required IReadOnlyList<string> Strings { get; init; }

        /// <summary>Event type and data of the events the scanner reads structurally.</summary>
        public required IReadOnlyList<(string EventType, string DataJson)> Events { get; init; }

        /// <summary>The caller's replacements; a domain replaced there gives its UPNs the caller's domain.</summary>
        public required IReadOnlyDictionary<string, string> Overrides { get; init; }
    }

    /// <summary>
    /// Finds the identities of a session (people, device, domains, certificates, network addresses) and suggests a
    /// replacement for each. Suggestions derive from the new session id, so a dry run and the copy with its plan
    /// token suggest the same values, and they do not depend on the order in which the values were found.
    /// </summary>
    internal static class SessionIdentityScanner
    {
        /// <summary>Names for people when the caller brings none (first.last).</summary>
        public static readonly IReadOnlyList<string> BuiltInNamePool = new[]
        {
            "leia.organa", "han.solo", "obi-wan.kenobi", "padme.amidala", "lando.calrissian", "mace.windu",
            "ahsoka.tano", "rey.skywalker", "poe.dameron", "cassian.andor", "jyn.erso", "din.djarin",
            "hera.syndulla", "kanan.jarrus", "ezra.bridger", "sabine.wren", "wedge.antilles", "mon.mothma",
            "bail.organa", "qui-gon.jinn", "anakin.skywalker", "beru.lars", "owen.lars", "biggs.darklighter",
            "saw.gerrera", "chirrut.imwe", "baze.malbus", "bodhi.rook", "galen.erso", "bo-katan.kryze",
        };

        /// <summary>Microsoft's own domains (and their subdomains) name no customer.</summary>
        private static readonly string[] VendorDomains =
            { "microsoft.com", "windows.com", "microsoftonline.com", "windowsazure.com", "azure.com" };

        private const string OnMicrosoftSuffix = ".onmicrosoft.com";

        // Windows inbox and provisioning accounts and profile folders: never a person.
        private static readonly HashSet<string> BuiltInAccounts = new(StringComparer.OrdinalIgnoreCase)
        {
            "administrator", "guest", "defaultaccount", "wdagutilityaccount", "defaultuser0", "defaultuser1",
            "defaultuser2", "default", "default user", "all users", "public", "wsiaccount", "systemprofile",
            "localservice", "networkservice", "system", "foouser", "kioskuser0", "autopilotuser", "cloudpcuser",
            "wlapsadmin",
        };

        private static readonly HashSet<string> PersonStopwords = new(StringComparer.OrdinalIgnoreCase)
        {
            "autopilot", "intune", "admin", "user", "users", "test", "temp", "setup", "local", "kiosk", "service",
            "scan", "print", "install", "default", "windows", "microsoft", "azure", "azuread", "monitor", "agent",
            "support", "helpdesk", "it", "guest",
        };

        // The first part of a "word\word" pair that is a path, a registry hive or a built-in principal, not a domain.
        private static readonly HashSet<string> NetBiosSkip = new(StringComparer.OrdinalIgnoreCase)
        {
            "nt authority", "authority", "nt service", "service", "builtin", "iis apppool", "window manager",
            "font driver host", "azuread", "microsoft", "windows", "hklm", "hkcu", "hkey_local_machine",
            "hkey_current_user", "software", "system", "currentcontrolset", "services", "policies", "program files",
            "programdata", "users", "windowsapps", "c", "d", "e", "device", "vendor", "msft", "config", "packages",
            "local", "appdata", "roaming", "temp",
        };

        // Public DNS resolvers are no identity of the customer.
        private static readonly HashSet<string> PublicResolvers = new(StringComparer.Ordinal)
        {
            "8.8.8.8", "8.8.4.4", "1.1.1.1", "1.0.0.1", "9.9.9.9", "149.112.112.112", "208.67.222.222", "208.67.220.220",
        };

        // Serial numbers firmware fills in when the vendor did not: replacing one would rewrite unrelated text.
        private static readonly HashSet<string> PlaceholderSerials = new(StringComparer.OrdinalIgnoreCase)
        {
            "system serial number", "to be filled by o.e.m.", "default string", "not specified", "chassis serial number",
            "none", "n/a", "invalid", "0123456789", "123456789",
        };

        // local_admin_analysis lists names under "checks" (the unexpected_* lists, role_violations) and at the top
        // level of the event data (the logged-in lists); both levels are read.
        private static readonly string[] LocalAdminLists =
        {
            "unexpected_profiles", "unexpected_accounts", "unexpected_admin_members", "role_violations",
            "dynamically_allowed_users", "logged_in_local_accounts",
        };

        // windows_laps names the device's LAPS account; a name of the tenant's choosing can carry its abbreviation.
        private static readonly string[] LapsNames = { "account_name", "managed_account" };

        private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.Compiled;

        private static readonly Regex Upn = new(
            @"[A-Za-z0-9._%+\-']+@([A-Za-z0-9.\-]+\.[A-Za-z]{2,})", Options, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex Thumbprint = new(
            @"(?<![0-9A-Fa-f])[0-9A-Fa-f]{40}(?![0-9A-Fa-f])", Options, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex Mac = new(
            @"(?<![0-9A-Fa-f:\-])(?:[0-9A-Fa-f]{2}[:\-]){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f:\-])", Options, SessionCopyReplacer.MatchTimeout);

        // Twelve digits without separators are an address only under a key that says so: the agent writes the
        // adapter's address in .NET's spelling ("macAddress":"00155D…"). Elsewhere they are ids of anything.
        private static readonly Regex MacField = new(
            @"(?<![A-Za-z])[A-Za-z]*Mac(?:Address)?(?:\\*"")?[ \t]*[:=][ \t]*(?:\\*"")?([0-9A-Fa-f]{12})(?![0-9A-Za-z])",
            Options | RegexOptions.IgnoreCase, SessionCopyReplacer.MatchTimeout);

        // An address is an identity only where the field says so (outbound or public IP, gateway, DNS, adapter
        // address); a dotted quad elsewhere is almost always a product version (1.104.102.0).
        private static readonly Regex IpField = new(
            @"(?:""[A-Za-z_]*(?:ip|Ip|IP|gateway|Gateway|dns|Dns|address|Address)[A-Za-z_0-9]*""\s*:\s*""?|Outbound IP |IP(?:v4)?[: ]+)((?:[0-9]{1,3}\.){3}[0-9]{1,3})(?![0-9.])",
            Options, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex OnMicrosoft = new(
            @"[a-z0-9\-]+\.onmicrosoft\.com", Options | RegexOptions.IgnoreCase, SessionCopyReplacer.MatchTimeout);

        // The rest of a JSON-escaped character (\u0022) glued to the front of a value.
        private static readonly Regex JsonEscapePrefix = new(@"^u00[0-9a-fA-F]{2}", Options, SessionCopyReplacer.MatchTimeout);

        // C:\Users\<name>\...
        private static readonly Regex ProfilePath = new(
            @"Users\\+([A-Za-z][A-Za-z0-9._\-]{2,40})(?=[\\""'/ ,;)]|$)", Options, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex NetBiosUser = new(
            @"(?<![A-Za-z0-9])([A-Za-z][A-Za-z0-9\-]{2,15})\\+([A-Za-z][A-Za-z0-9._\-]{2,40})(?![A-Za-z0-9])",
            Options, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex HexOnly = new(@"^[0-9A-Fa-f\-]+$", Options, SessionCopyReplacer.MatchTimeout);

        // The Autopilot profile carries the tenant's own domain and its device-name template, also JSON-escaped.
        private static readonly Regex ProfileTenantDomain = new(
            @"CloudAssignedTenantDomain\\?""\s*:\s*\\?""([A-Za-z0-9.\-]+)", Options, SessionCopyReplacer.MatchTimeout);

        private static readonly Regex ProfileDeviceNameTemplate = new(
            @"CloudAssignedDeviceName\\?""\s*:\s*\\?""([^""\\%]*)(%[^""\\]*)", Options, SessionCopyReplacer.MatchTimeout);

        private const string GuidPattern = "[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}";

        // The device's Entra, Intune or Autopilot id under a key that says so: JSON, also JSON-escaped (the Autopilot
        // profile's AadDeviceId and ZtdRegistrationId), "key : value" text (dsregcmd's DeviceId) and reg query output
        // (EntDMID). Other GUIDs of the profile (MDM app id, correlation ids) are no device identity and stay.
        private static readonly Regex DeviceIdField = new(
            @"(?<![A-Za-z])(?:[A-Za-z]*DeviceId|EntDMID|ZtdRegistrationId|ZtdId)(?:\\*"")?[ \t]*(?::|=|[ \t]+REG_SZ[ \t]+)[ \t]*(?:\\*"")?\{?("
            + GuidPattern + ")(?![0-9A-Fa-f])",
            Options | RegexOptions.IgnoreCase, SessionCopyReplacer.MatchTimeout);

        // A device certificate is issued to the device's id: "CN=<guid>" (Entra join and Intune MDM certificates).
        private static readonly Regex CertificateSubjectId = new(
            @"(?<![A-Za-z])CN=\{?(" + GuidPattern + ")(?![0-9A-Fa-f])",
            Options | RegexOptions.IgnoreCase, SessionCopyReplacer.MatchTimeout);

        // dsregcmd names the tenant ("TenantName : Contoso Ltd", a line of the output, JSON-escaped in event data).
        // The value ends at the line: an empty field must not take the next line as the name.
        private static readonly Regex TenantNameField = new(
            @"(?<![A-Za-z])Tenant(?:Display)?Name(?:\\*"")?[ \t]*[:=][ \t]*(?:\\*"")?([^\\\r\n""]{2,120})",
            Options | RegexOptions.IgnoreCase, SessionCopyReplacer.MatchTimeout);

        private const string DevicePrefix = "DESKTOP-";
        private const string UpperAlphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        private const string UpperLetters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        private const string Hex = "0123456789ABCDEF";

        public static List<SessionCopySuggestion> Scan(SessionIdentityScanInput input)
        {
            var found = new Suggestions();
            var key = Encoding.UTF8.GetBytes("session-copy\n" + input.NewSessionId.ToLowerInvariant());

            if (IsReplaceableDeviceName(input.DeviceName))
                found.Add(SessionCopyReplacementKinds.Device, input.DeviceName!, DeviceName(key, input.DeviceName!));
            if (IsReplaceableSerial(input.SerialNumber))
                found.Add(SessionCopyReplacementKinds.Serial, input.SerialNumber!, Serial(key, input.SerialNumber!));

            var upns = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var domains = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var thumbprints = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var macs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var ips = new SortedSet<string>(StringComparer.Ordinal);
            var persons = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var deviceIds = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var tenantNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Guid.TryParse(input.AutopilotDeviceId, out var autopilotDeviceId) && autopilotDeviceId != Guid.Empty)
                deviceIds.Add(input.AutopilotDeviceId!.Trim());

            foreach (var text in input.Strings)
            {
                if (string.IsNullOrEmpty(text))
                    continue;
                foreach (Match m in DeviceIdField.Matches(text))
                    deviceIds.Add(m.Groups[1].Value);
                foreach (Match m in CertificateSubjectId.Matches(text))
                    deviceIds.Add(m.Groups[1].Value);
                foreach (Match m in TenantNameField.Matches(text))
                {
                    var name = m.Groups[1].Value.Trim();
                    if (IsTenantName(name))
                        tenantNames.Add(name);
                }
                foreach (Match m in Upn.Matches(text))
                {
                    var domain = m.Groups[1].Value.ToLowerInvariant();
                    if (IsVendorDomain(domain))
                        continue;
                    upns.Add(JsonEscapePrefix.Replace(m.Value, string.Empty));
                    domains.Add(domain);
                }
                foreach (Match m in Thumbprint.Matches(text))
                {
                    // "2.0.1446+52ae6541…" is the agent build hash (SemVer metadata), not a certificate.
                    if (m.Index > 0 && text[m.Index - 1] == '+')
                        continue;
                    thumbprints.Add(m.Value);
                }
                foreach (Match m in Mac.Matches(text))
                    macs.Add(m.Value);
                foreach (Match m in MacField.Matches(text))
                    macs.Add(m.Groups[1].Value);
                foreach (Match m in IpField.Matches(text))
                {
                    var ip = m.Groups[1].Value;
                    if (IsPublicIpv4(ip) && !PublicResolvers.Contains(ip))
                        ips.Add(ip);
                }
                foreach (Match m in OnMicrosoft.Matches(text))
                    domains.Add(JsonEscapePrefix.Replace(m.Value.ToLowerInvariant(), string.Empty));
                foreach (Match m in ProfilePath.Matches(text))
                    persons.Add(m.Groups[1].Value);
            }

            if (!string.IsNullOrWhiteSpace(input.SourceDomain))
                domains.Add(input.SourceDomain!.Trim().ToLowerInvariant());

            // Only a name the data carries: an unresolved one blocks the copy.
            var sourceName = input.SourceOrganizationName?.Trim();
            if (!string.IsNullOrEmpty(sourceName) && IsTenantName(sourceName)
                && input.Strings.Any(s => s != null && s.IndexOf(sourceName, StringComparison.OrdinalIgnoreCase) >= 0))
                tenantNames.Add(sourceName);

            foreach (var (eventType, dataJson) in input.Events)
            {
                if (string.Equals(eventType, "local_admin_analysis", StringComparison.Ordinal))
                    AddLocalAdminNames(dataJson, persons);
                else if (string.Equals(eventType, "autopilot_profile", StringComparison.Ordinal))
                {
                    foreach (Match m in ProfileTenantDomain.Matches(dataJson))
                        domains.Add(m.Groups[1].Value.ToLowerInvariant());
                    foreach (Match m in ProfileDeviceNameTemplate.Matches(dataJson))
                    {
                        var prefix = m.Groups[1].Value;
                        var rest = m.Groups[2].Value;
                        if (prefix.Length > 0 && !string.Equals(prefix, DevicePrefix, StringComparison.OrdinalIgnoreCase))
                            found.AddOrReplace(SessionCopyReplacementKinds.DeviceNameTemplate, prefix + rest, DevicePrefix + rest);
                    }
                }
            }

            persons.RemoveWhere(p => !IsPerson(p));
            foreach (var upn in upns)
            {
                var local = upn.Split('@', 2)[0];
                if (local.Length >= 3 && !BuiltInAccounts.Contains(local) && !PersonStopwords.Contains(local))
                    persons.Add(local);
            }

            // A NETBIOS\user pair names a customer NetBIOS domain only when its user part is a known person: every
            // registry or file path is a "word\word" pair too.
            var netBios = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!input.SameTenant)
            {
                foreach (var text in input.Strings)
                {
                    if (string.IsNullOrEmpty(text) || text.IndexOf('\\') < 0)
                        continue;
                    foreach (Match m in NetBiosUser.Matches(text))
                    {
                        var domain = m.Groups[1].Value;
                        if (persons.Contains(m.Groups[2].Value)
                            && !NetBiosSkip.Contains(domain)
                            && !domain.StartsWith("hk", StringComparison.OrdinalIgnoreCase))
                            netBios.Add(domain);
                    }
                }
            }

            var pool = Shuffle(key, input.NamePool);
            var poolNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string PoolName(string person)
            {
                if (!poolNames.TryGetValue(person, out var name))
                {
                    var i = poolNames.Count;
                    name = pool[i % pool.Count] + (i < pool.Count ? string.Empty : (i / pool.Count + 1).ToString(CultureInfo.InvariantCulture));
                    poolNames[person] = name;
                }
                return name;
            }

            foreach (var upn in upns)
            {
                var parts = upn.Split('@', 2);
                var name = PoolName(parts[0]);
                var domain = input.SameTenant ? parts[1] : DomainReplacement(input, parts[1]);
                found.Add(SessionCopyReplacementKinds.Upn, upn, domain == null ? null : name + "@" + domain);
            }
            foreach (var person in persons)
            {
                if (!upns.Any(u => string.Equals(u, person, StringComparison.OrdinalIgnoreCase)))
                    found.Add(SessionCopyReplacementKinds.Person, person, PoolName(person));
            }

            if (!input.SameTenant)
            {
                var targetNetBios = NetBiosName(input.TargetDomain);
                foreach (var domain in netBios)
                    found.Add(SessionCopyReplacementKinds.NetBios, domain, targetNetBios);

                foreach (var domain in domains.OrderByDescending(d => d.Length).ThenBy(d => d, StringComparer.Ordinal))
                {
                    if (string.Equals(domain, input.TargetDomain?.Trim(), StringComparison.OrdinalIgnoreCase))
                        continue;
                    found.AddOrReplace(SessionCopyReplacementKinds.Domain, domain, DomainReplacement(input, domain));
                }

                // Without a company name of the target the name stays unresolved: a made-up one would read as real.
                var targetName = string.IsNullOrWhiteSpace(input.TargetOrganizationName) ? null : input.TargetOrganizationName!.Trim();
                foreach (var name in tenantNames)
                {
                    if (!string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase))
                        found.Add(SessionCopyReplacementKinds.TenantName, name, targetName);
                }
            }

            foreach (var deviceId in deviceIds)
                found.AddOrReplace(SessionCopyReplacementKinds.DeviceId, deviceId, DeviceGuid(key, deviceId));

            foreach (var thumbprint in thumbprints)
                found.AddOrReplace(SessionCopyReplacementKinds.Thumbprint, thumbprint, HexString(Derive(key, "thumbprint", thumbprint, 20)));
            AddUnseparatedSpellings(macs, input.Strings);
            foreach (var mac in macs)
                found.AddOrReplace(SessionCopyReplacementKinds.Mac, mac, MacAddress(key, mac));
            var n = 0;
            foreach (var ip in ips)
                found.AddOrReplace(SessionCopyReplacementKinds.Ip, ip, "203.0.113." + ((n++ % 250) + 1).ToString(CultureInfo.InvariantCulture));

            return found.ToList();
        }

        /// <summary>
        /// The replacement of a source domain: the caller's, else the target's domain name; a source
        /// <c>onmicrosoft.com</c> domain only gets one when the target is known by such a domain itself.
        /// </summary>
        private static string? DomainReplacement(SessionIdentityScanInput input, string domain)
        {
            if (input.Overrides.TryGetValue(domain, out var replacement))
                return replacement;
            var target = input.TargetDomain?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(target))
                return null;
            if (domain.EndsWith(OnMicrosoftSuffix, StringComparison.OrdinalIgnoreCase))
                return target.EndsWith(OnMicrosoftSuffix, StringComparison.Ordinal) ? target : null;
            return target;
        }

        /// <summary>The first label of the target's domain name, upper case, at most 15 characters.</summary>
        internal static string? NetBiosName(string? targetDomain)
        {
            var label = targetDomain?.Trim().Split('.')[0];
            if (string.IsNullOrEmpty(label))
                return null;
            label = label.ToUpperInvariant();
            return label.Length > 15 ? label.Substring(0, 15) : label;
        }

        private static void AddLocalAdminNames(string dataJson, ISet<string> persons)
        {
            if (string.IsNullOrWhiteSpace(dataJson))
                return;
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(dataJson);
            }
            catch (JsonException)
            {
                return;
            }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return;
                var checks = root.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
                foreach (var list in LocalAdminLists)
                {
                    AddNames(root, list, persons);
                    if (checks.ValueKind == JsonValueKind.Object)
                        AddNames(checks, list, persons);
                }
                if (root.TryGetProperty("windows_laps", out var laps) && laps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var name in LapsNames)
                    {
                        if (laps.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                            && !string.IsNullOrEmpty(value.GetString()))
                            persons.Add(value.GetString()!);
                    }
                }
            }
        }

        private static void AddNames(JsonElement parent, string list, ISet<string> persons)
        {
            if (!parent.TryGetProperty(list, out var names) || names.ValueKind != JsonValueKind.Array)
                return;
            foreach (var item in names.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var name = item.GetString() ?? string.Empty;
                var last = name.Split('\\')[^1];
                if (last.Length > 0)
                    persons.Add(last);
            }
        }

        private static bool IsPerson(string name)
            => name.Length >= 3
               && !BuiltInAccounts.Contains(name)
               && !PersonStopwords.Contains(name)
               && !HexOnly.IsMatch(name)
               && !name.StartsWith("s-1-", StringComparison.OrdinalIgnoreCase);

        private static bool IsVendorDomain(string domain)
            => VendorDomains.Any(v => domain == v || domain.EndsWith("." + v, StringComparison.Ordinal));

        // A name like "Test" would be replaced in every text of the session; a domain or address is found elsewhere.
        private static bool IsTenantName(string name)
            => name.Length >= 3
               && !PersonStopwords.Contains(name)
               && !BuiltInAccounts.Contains(name)
               && !HexOnly.IsMatch(name)
               && name.IndexOf('@') < 0
               && !(name.IndexOf(' ') < 0 && name.IndexOf('.') >= 0);

        private static bool IsReplaceableDeviceName(string? name)
            => !string.IsNullOrWhiteSpace(name) && name.Trim().Length >= 4;

        private static bool IsReplaceableSerial(string? serial)
            => !string.IsNullOrWhiteSpace(serial)
               && serial.Trim().Length >= 5
               && serial.Any(char.IsAsciiDigit)
               && !PlaceholderSerials.Contains(serial.Trim());

        /// <summary>Not private, loopback, link-local, shared (CGNAT), documentation, benchmark, multicast or reserved.</summary>
        internal static bool IsPublicIpv4(string text)
        {
            var parts = text.Split('.');
            if (parts.Length != 4)
                return false;
            var o = new int[4];
            for (var i = 0; i < 4; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out o[i]) || o[i] > 255)
                    return false;
            }
            return !(o[0] == 0
                     || o[0] == 10
                     || o[0] == 127
                     || (o[0] == 100 && o[1] >= 64 && o[1] <= 127)
                     || (o[0] == 169 && o[1] == 254)
                     || (o[0] == 172 && o[1] >= 16 && o[1] <= 31)
                     || (o[0] == 192 && o[1] == 0 && (o[2] == 0 || o[2] == 2))
                     || (o[0] == 192 && o[1] == 168)
                     || (o[0] == 198 && (o[1] == 18 || o[1] == 19))
                     || (o[0] == 198 && o[1] == 51 && o[2] == 100)
                     || (o[0] == 203 && o[1] == 0 && o[2] == 113)
                     || o[0] >= 224);
        }

        private static string DeviceName(byte[] key, string name)
        {
            var bytes = Derive(key, "device", name, 7);
            var chars = new char[7];
            for (var i = 0; i < chars.Length; i++)
                chars[i] = UpperAlphanumeric[bytes[i] % UpperAlphanumeric.Length];
            return DevicePrefix + new string(chars);
        }

        /// <summary>Same shape as the source: a digit for a digit, a letter for a letter, everything else kept.</summary>
        private static string Serial(byte[] key, string serial)
        {
            var bytes = Derive(key, "serial", serial, serial.Length);
            var chars = serial.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (char.IsAsciiDigit(chars[i]))
                    chars[i] = (char)('0' + bytes[i] % 10);
                else if (char.IsAsciiLetter(chars[i]))
                    chars[i] = UpperLetters[bytes[i] % UpperLetters.Length];
            }
            return new string(chars);
        }

        /// <summary>
        /// The Delivery Optimization group id ends in the gateway's address without separators, in lower case like
        /// any GUID: an address found with separators is also looked for in that spelling.
        /// </summary>
        private static void AddUnseparatedSpellings(SortedSet<string> macs, IReadOnlyList<string> strings)
        {
            foreach (var digits in macs.Select(MacDigits).Where(d => !macs.Contains(d)).Distinct().ToList())
            {
                foreach (var text in strings)
                {
                    var at = text?.IndexOf(digits, StringComparison.OrdinalIgnoreCase) ?? -1;
                    if (at >= 0)
                    {
                        macs.Add(text!.Substring(at, digits.Length));
                        break;
                    }
                }
            }
        }

        private static string MacDigits(string mac) => mac.Replace(":", string.Empty).Replace("-", string.Empty).ToUpperInvariant();

        /// <summary>
        /// A locally administered unicast address in the source's spelling (separator ':', '-' or none, and its case),
        /// derived from the twelve digits alone: every spelling of one address gets the same new one.
        /// </summary>
        private static string MacAddress(byte[] key, string mac)
        {
            var bytes = Derive(key, "mac", MacDigits(mac), 12);
            var separator = mac.Contains(':') ? ":" : mac.Contains('-') ? "-" : string.Empty;
            var octets = new string[6];
            octets[0] = new string(new[] { Hex[bytes[0] % 16], "26AE"[bytes[1] % 4] });
            for (var i = 1; i < 6; i++)
                octets[i] = new string(new[] { Hex[bytes[2 * i] % 16], Hex[bytes[2 * i + 1] % 16] });
            var address = string.Join(separator, octets);
            return mac.Any(char.IsAsciiLetterLower) && !mac.Any(char.IsAsciiLetterUpper) ? address.ToLowerInvariant() : address;
        }

        private static string HexString(byte[] bytes) => Convert.ToHexString(bytes);

        /// <summary>A version-4 GUID derived from the new session id and the source id, the same for any case of it.</summary>
        private static string DeviceGuid(byte[] key, string deviceId)
        {
            var bytes = Derive(key, "deviceid", deviceId.ToLowerInvariant(), 16);
            // Guid(byte[]) reads the third group little-endian: its high byte (the version) is bytes[7].
            bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            return new Guid(bytes).ToString("D");
        }

        /// <summary>The pool in an order derived from the new session id.</summary>
        private static List<string> Shuffle(byte[] key, IReadOnlyList<string> pool)
            => pool
                .Select(name => (name, rank: Convert.ToHexString(Derive(key, "pool", name, 16))))
                .OrderBy(p => p.rank, StringComparer.Ordinal)
                .Select(p => p.name)
                .ToList();

        /// <summary><paramref name="count"/> bytes derived from the new session id, a label and the source value.</summary>
        private static byte[] Derive(byte[] key, string label, string value, int count)
        {
            var result = new byte[count];
            var written = 0;
            for (var block = 0; written < count; block++)
            {
                var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(label + "\n" + value + "\n" + block.ToString(CultureInfo.InvariantCulture)));
                var take = Math.Min(hash.Length, count - written);
                Array.Copy(hash, 0, result, written, take);
                written += take;
            }
            return result;
        }

        /// <summary>Suggestions keyed by source value, ignoring case, in the order they were found.</summary>
        private sealed class Suggestions
        {
            private readonly Dictionary<string, int> _index = new(StringComparer.OrdinalIgnoreCase);
            private readonly List<SessionCopySuggestion> _items = new();

            /// <summary>The first suggestion for a value wins.</summary>
            public void Add(string kind, string from, string? to)
            {
                if (_index.ContainsKey(from))
                    return;
                _index[from] = _items.Count;
                _items.Add(new SessionCopySuggestion(kind, from, to));
            }

            /// <summary>The last suggestion for a value wins.</summary>
            public void AddOrReplace(string kind, string from, string? to)
            {
                if (_index.TryGetValue(from, out var i))
                    _items[i] = new SessionCopySuggestion(kind, from, to);
                else
                    Add(kind, from, to);
            }

            public List<SessionCopySuggestion> ToList() => _items.ToList();
        }
    }
}
