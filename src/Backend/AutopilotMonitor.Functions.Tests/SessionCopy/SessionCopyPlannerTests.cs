using System.Globalization;
using System.Text.Json.Nodes;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// The rows a copy writes: every key in the target tenant under the new session id, values rewritten in one pass,
/// times shifted with the row keys that encode them, the inventory counted under the rewritten names, and every check
/// that stops a plan from being written.
/// </summary>
public class SessionCopyPlannerTests
{
    private const string SourceTenant = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string TargetTenant = "bbbbbbbb-0000-4000-8000-000000000002";
    private const string SourceSession = "cccccccc-0000-4000-8000-000000000003";
    private const string NewSession = "dddddddd-0000-4000-8000-000000000004";
    private const string EventPartition = SourceTenant + "_" + SourceSession;

    private static readonly DateTime Started = new(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static readonly SessionCopyReplacement TenantDomain = new() { From = "contoso.onmicrosoft.com", To = "tatooine.onmicrosoft.com" };

    [Fact]
    public void A_scrubbed_copy_lands_in_the_target_under_the_new_session_id()
    {
        var plan = Plan(Source(StandardRows()), replacements: new[] { TenantDomain });

        Assert.True(plan.IsClean, Report(plan));
        foreach (var row in plan.Rows)
        {
            foreach (var text in new[] { row.PartitionKey, row.RowKey }.Concat(row.Values.Values.Select(v => v?.ToString() ?? string.Empty)))
            {
                Assert.DoesNotContain(SourceTenant, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(SourceSession, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("jdoe", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("CX-LAPTOP-0042", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        var session = Single(plan, Constants.TableNames.Sessions);
        Assert.Equal((TargetTenant, NewSession), (session.PartitionKey, session.RowKey));
        Assert.Equal(NewSession, session.GetString("SessionId"));
        Assert.Equal(Guid.Parse(TargetTenant), session.Values["TenantGuid"]);
        Assert.StartsWith("DESKTOP-", session.GetString("DeviceName"));
        Assert.Equal(Single(plan, Constants.TableNames.SessionsIndex).RowKey, session.GetString("IndexRowKey"));
        foreach (var dropped in new[] { "DeletionState", "DiagnosticsBlobName", "OwnerUpn", "GeoAsn", "GeoAsOrg" })
            Assert.False(session.Values.ContainsKey(dropped), dropped);
        Assert.False(Single(plan, Constants.TableNames.SessionsIndex).Values.ContainsKey("PendingActionsJson"));
        Assert.False(Single(plan, Constants.TableNames.EventSessionIndex).Values.ContainsKey("InventoryDecremented"));

        var lookup = Single(plan, Constants.TableNames.SessionTenantLookup);
        Assert.Equal((NewSession, "tenant", TargetTenant), (lookup.PartitionKey, lookup.RowKey, lookup.GetString("TenantId")));

        Assert.Equal(new Dictionary<string, int>
        {
            [Constants.TableNames.Events] = 2,
            [Constants.TableNames.EventSessionIndex] = 1,
            [Constants.TableNames.EventTypeIndex] = 1,
            [Constants.TableNames.SessionInventoryContributions] = 1,
            [Constants.TableNames.SessionsIndex] = 1,
            [Constants.TableNames.Sessions] = 1,
            [Constants.TableNames.SessionTenantLookup] = 1,
            [Constants.TableNames.SessionAnnotations] = 1,
        }, plan.RowsByTable());
    }

    [Fact]
    public void Shifted_times_move_the_row_keys_that_encode_them_and_events_get_ids_of_the_copy()
    {
        var plan = Plan(Source(StandardRows()), days: 3, replacements: new[] { TenantDomain });

        Assert.True(plan.IsClean, Report(plan));
        var session = Single(plan, Constants.TableNames.Sessions);
        Assert.Equal(Started.AddDays(3), session.Values["StartedAt"]);
        var indexRowKey = RowKeyCodec.InvertedTicks(Started.AddDays(3)) + "_" + NewSession;
        Assert.Equal(indexRowKey, Single(plan, Constants.TableNames.SessionsIndex).RowKey);
        Assert.Equal(indexRowKey, session.GetString("IndexRowKey"));
        Assert.Equal(RowKeyCodec.InvertedTicks(Started.AddMinutes(1).AddDays(3)) + "_" + NewSession,
            Single(plan, Constants.TableNames.EventTypeIndex).RowKey);

        var profile = plan.Rows.Single(r => r.Table == Constants.TableNames.Events && r.GetString("EventType") == "autopilot_profile");
        Assert.Equal(EventRowKey(1, Started.AddMinutes(1).AddDays(3)), profile.RowKey);
        Assert.Equal(SessionCopyPlanner.NameBasedGuid(Guid.Parse(NewSession), EventId(1)).ToString("D"), profile.GetString("EventId"));

        Assert.Contains(plan.TimeChanges, c => c.Column == "StartedAt"
            && c.From == Started.ToString("o", CultureInfo.InvariantCulture)
            && c.To == Started.AddDays(3).ToString("o", CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_name_based_event_id_is_a_version_5_guid()
    {
        // The DNS-namespace example vector of name-based (version 5) UUIDs.
        var id = SessionCopyPlanner.NameBasedGuid(Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8"), "python.org");

        Assert.Equal("886313e1-3b8a-5372-9b90-0c9aee199e5d", id.ToString("D"));
    }

    [Fact]
    public void A_shift_past_now_blocks_unless_the_future_is_allowed()
    {
        var blocked = Plan(Source(StandardRows()), days: 60, replacements: new[] { TenantDomain });
        var allowed = Plan(Source(StandardRows()), days: 60, allowFuture: true, replacements: new[] { TenantDomain });

        Assert.Contains(blocked.Blockers, b => b.Contains("StartedAt after now", StringComparison.Ordinal));
        Assert.True(allowed.IsClean, Report(allowed));
    }

    [Fact]
    public void A_location_replaces_the_place_and_drops_the_network_operator_even_without_scrub()
    {
        var geo = new SessionCopyGeo { City = "Munich", Region = "Bavaria", Country = "DE", Latitude = 48.13743, Longitude = 11.57549 };

        var plan = Plan(Source(StandardRows()), scrub: false, geo: geo);

        var session = Single(plan, Constants.TableNames.Sessions);
        Assert.Equal(("Munich", "Bavaria", "DE", "48.1374,11.5755"),
            (session.GetString("GeoCity"), session.GetString("GeoRegion"), session.GetString("GeoCountry"), session.GetString("GeoLoc")));
        Assert.False(session.Values.ContainsKey("GeoAsn"));
        Assert.False(Single(plan, Constants.TableNames.SessionsIndex).Values.ContainsKey("GeoAsn"));

        var location = plan.Rows.Single(r => r.GetString("EventType") == "device_location");
        var data = JsonNode.Parse(location.GetString("DataJson")!)!.AsObject();
        Assert.Equal("Munich", (string?)data["city"]);
        Assert.Equal("48.1374,11.5755", (string?)data["loc"]);
        Assert.False(data.ContainsKey("asn"));
        Assert.False(data.ContainsKey("asOrg"));
        Assert.Equal("Device location: Munich, Bavaria, DE (via ipinfo)", location.GetString("Message"));
    }

    [Fact]
    public void A_scrub_drops_the_network_operator_and_keeps_the_place()
    {
        var scrubbed = Plan(Source(StandardRows()), replacements: new[] { TenantDomain });
        var plain = Plan(Source(StandardRows()), scrub: false);

        var location = scrubbed.Rows.Single(r => r.GetString("EventType") == "device_location");
        Assert.Equal("Device location: Springfield, Oregon, US (via ipinfo)", location.GetString("Message"));
        Assert.DoesNotContain("asn", location.GetString("DataJson")!, StringComparison.Ordinal);
        Assert.Equal("Springfield", Single(scrubbed, Constants.TableNames.Sessions).GetString("GeoCity"));

        Assert.Equal("AS64500", Single(plain, Constants.TableNames.Sessions).GetString("GeoAsn"));
    }

    [Fact]
    public void A_value_glued_into_a_word_is_reported_until_a_replacement_covers_it()
    {
        var rows = StandardRows();
        rows.Add(Event(3, Started.AddMinutes(3), "file_saved", "{}", @"Saved C:\Users\jdoe\Pictures\jdoePhoto.png"));

        var leaking = Plan(Source(rows), replacements: new[] { TenantDomain });
        var covered = Plan(Source(rows), replacements: new[]
        {
            TenantDomain, new SessionCopyReplacement { From = "jdoePhoto", To = "leiaPhoto" },
        });

        var leak = Assert.Single(leaking.Leaks);
        Assert.Equal((Constants.TableNames.Events, "Message", "jdoe"), (leak.Table, leak.Column, leak.Value));
        Assert.Contains("jdoePhoto.png", leak.Context, StringComparison.Ordinal);
        Assert.False(leaking.IsClean);

        Assert.Empty(covered.Leaks);
        Assert.Contains(covered.Replacements, r => r.From == "jdoePhoto" && r.Kind == SessionCopyReplacementKinds.Manual);
        Assert.True(covered.IsClean, Report(covered));
    }

    [Fact]
    public void Inventory_counters_carry_the_rewritten_names_once_each_and_the_contributions_row_follows()
    {
        var keys = new List<DeletionDecrementKey>
        {
            new() { Vendor = "contoso", Name = "contoso vpn client", Version = "1.0" },
            new() { Vendor = "fabrikam", Name = "fabrikam vpn client", Version = "1.0" },
            new() { Vendor = "microsoft", Name = "edge", Version = "120.0" },
        };
        var source = Source(StandardRows(), keys);
        source.InventoryRows[TableStorageService.BuildSoftwareInventoryRowKey("contoso", "contoso vpn client", "1.0")] =
            new TableEntity(SourceTenant, "x")
            {
                ["DisplayName"] = "Contoso VPN Client", ["Publisher"] = "Contoso Ltd", ["RegistrySource"] = "HKLM",
                ["NormalizationConfidence"] = "high",
            };

        var plan = Plan(source, replacements: new[]
        {
            TenantDomain,
            new SessionCopyReplacement { From = "Contoso", To = "Tatooine" },
            new SessionCopyReplacement { From = "Fabrikam", To = "Tatooine" },
        });

        Assert.True(plan.IsClean, Report(plan));
        Assert.Equal(2, plan.Counters.Count);
        var vpn = plan.Counters.Single(c => c.NormalizedName == "tatooine vpn client");
        Assert.Equal(("tatooine", "1.0"), (vpn.NormalizedVendor, vpn.NormalizedVersion));
        Assert.Equal(("Tatooine VPN Client", "Tatooine Ltd", "HKLM", "high"), (vpn.DisplayName, vpn.Publisher, vpn.RegistrySource, vpn.NormalizationConfidence));
        Assert.Contains(plan.Counters, c => c.NormalizedVendor == "microsoft" && c.DisplayName == "edge");

        var contributions = Single(plan, Constants.TableNames.SessionInventoryContributions);
        var decoded = SoftwareKeysJsonCodec.Decode(contributions.GetString("SoftwareKeysJson")!, (bool)contributions.Values["IsCompressed"]!);
        Assert.Equal(
            new[] { "microsoft:edge:120.0", "tatooine:tatooine vpn client:1.0" },
            decoded.Select(k => k.Vendor + ":" + k.Name + ":" + k.Version).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(2, contributions.Values["KeyCount"]);
        Assert.Contains("Tatooine VPN Client", plan.FreeStrings.SoftwareNames);
    }

    [Fact]
    public void A_value_the_plan_cuts_says_that_it_goes_on()
    {
        var rows = StandardRows();
        var session = rows.Single(r => r.Table == Constants.TableNames.Sessions);
        session.Values["FailureReason"] = new string('a', 121);
        session.Values["OsName"] = new string('b', 120);
        rows.Add(Event(90, Started, "cut_message", "{}", new string('c', 161)));
        rows.Add(Event(91, Started, "whole_message", "{}", new string('d', 160)));

        var plan = Plan(Source(rows));

        Assert.Equal(new string('a', 120) + "…", plan.SessionRow["FailureReason"]);
        Assert.Equal(new string('b', 120), plan.SessionRow["OsName"]);
        Assert.Equal(new string('c', 160) + "…", plan.FreeStrings.SampleMessages["cut_message"]);
        Assert.Equal(new string('d', 160), plan.FreeStrings.SampleMessages["whole_message"]);
        // Only the report is cut, never the row that is written.
        Assert.Equal(new string('a', 121), Single(plan, Constants.TableNames.Sessions).GetString("FailureReason"));
    }

    [Fact]
    public void Counters_without_a_contributions_row_block()
    {
        var rows = StandardRows().Where(r => r.Table != Constants.TableNames.SessionInventoryContributions).ToList();
        var plan = Plan(Source(rows, new List<DeletionDecrementKey> { new() { Vendor = "microsoft", Name = "edge", Version = "120.0" } }),
            replacements: new[] { TenantDomain });

        Assert.Contains(plan.Blockers, b => b.Contains("no contributions row", StringComparison.Ordinal));
    }

    [Fact]
    public void A_session_without_a_handle_gets_one_from_its_session_row()
    {
        var rows = StandardRows().Where(r => r.Table != Constants.TableNames.EventSessionIndex).ToList();

        var plan = Plan(Source(rows), days: 2, replacements: new[] { TenantDomain });

        var handle = Single(plan, Constants.TableNames.EventSessionIndex);
        Assert.Equal((TargetTenant, NewSession), (handle.PartitionKey, handle.RowKey));
        Assert.Equal(Started.AddHours(1).AddDays(2), handle.Values["LastIngestAt"]);
        Assert.Equal(2, handle.Values["EventCount"]);
    }

    [Fact]
    public void A_table_the_copy_does_not_know_blocks()
    {
        var plan = Plan(Source(StandardRows(), unknown: new List<string> { "FutureTable" }), replacements: new[] { TenantDomain });

        Assert.Contains(plan.Blockers, b => b.Contains("FutureTable", StringComparison.Ordinal));
    }

    [Fact]
    public void A_row_outside_the_source_tenant_blocks()
    {
        var rows = StandardRows();
        rows.Add(Row(Constants.TableNames.Events, "ffffffff-0000-4000-8000-000000000009_" + SourceSession, EventRowKey(9, Started),
            ("EventType", "stray")));

        var plan = Plan(Source(rows), replacements: new[] { TenantDomain });

        Assert.Contains(plan.Blockers, b => b.Contains("would not land in the target tenant", StringComparison.Ordinal));
    }

    [Fact]
    public void Device_ids_and_the_tenant_names_leave_no_trace_in_the_copy()
    {
        const string entra = "6f1c2a3b-4d5e-4f60-8a71-92b3c4d5e6f7";
        const string intune = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        const string ztd = "11112222-3333-4444-8555-666677778888";
        var rows = StandardRows();
        rows.Add(Event(3, Started.AddMinutes(3), "gather_dsregcmd_status",
            "{\"output\":\"         DeviceId : " + entra + "\\r\\n       TenantName : Contoso Base\\r\\n\"}", "Gather: dsregcmd"));
        rows.Add(Event(4, Started.AddMinutes(4), "gather_machine_cert_store",
            "{\"output\":\"[{\\\"Subject\\\":  \\\"CN=" + intune + "\\\", \\\"Issuer\\\":  \\\"CN=Contoso Issuing\\\"}]\"}", "Gather: certificates"));
        rows.Add(Event(5, Started.AddMinutes(5), "autopilot_profile",
            "{\"PolicyJsonCache\":\"{\\\"AadDeviceId\\\": \\\"" + entra.ToUpperInvariant() + "\\\", \\\"ZtdRegistrationId\\\": \\\"" + ztd + "\\\"}\"}",
            "Autopilot profile configuration"));
        var sessionRow = rows.Single(r => r.Table == Constants.TableNames.Sessions);
        sessionRow.Values["AutopilotDeviceId"] = ztd;
        sessionRow.Values["EntraDeviceGuid"] = Guid.Parse(entra);

        var plan = Plan(Source(rows), replacements: new[] { TenantDomain }, sourceOrganization: "Contoso", targetOrganization: "Tatooine Demo");

        Assert.True(plan.IsClean, Report(plan));
        foreach (var row in plan.Rows)
        {
            foreach (var text in row.Values.Values.Select(v => v is Guid g ? g.ToString("D") : v?.ToString() ?? string.Empty))
            {
                foreach (var source in new[] { entra, intune, ztd, "Contoso" })
                    Assert.DoesNotContain(source, text, StringComparison.OrdinalIgnoreCase);
            }
        }
        var newEntra = Assert.IsType<Guid>(Single(plan, Constants.TableNames.Sessions).Values["EntraDeviceGuid"]).ToString("D");
        var dsregcmd = plan.Rows.Single(r => r.GetString("EventType") == "gather_dsregcmd_status").GetString("DataJson")!;
        Assert.Contains("DeviceId : " + newEntra, dsregcmd, StringComparison.Ordinal);
        Assert.Contains("TenantName : Tatooine Demo", dsregcmd, StringComparison.Ordinal);
        Assert.Contains("CN=Tatooine Demo Issuing",
            plan.Rows.Single(r => r.GetString("EventType") == "gather_machine_cert_store").GetString("DataJson"), StringComparison.Ordinal);

        var unnamed = Plan(Source(rows), replacements: new[] { TenantDomain }, sourceOrganization: "Contoso");
        Assert.Equal(new[] { "Contoso", "Contoso Base" },
            unnamed.Unresolved.Where(u => u.Kind == SessionCopyReplacementKinds.TenantName).Select(u => u.Value).OrderBy(v => v, StringComparer.Ordinal));
    }

    [Fact]
    public void A_mac_leaves_no_trace_in_the_copy_in_any_spelling()
    {
        var rows = StandardRows();
        rows.Add(Event(3, Started.AddMinutes(3), "network_interface_info",
            "{\"adapterName\":\"Ethernet\",\"macAddress\":\"AABBCC00006F\"}", "Active interface: Ethernet"));
        rows.Add(Event(4, Started.AddMinutes(4), "do_group_id_auto_set",
            "{\"groupId\":\"00063065-0000-00a8-0101-aabbcc000007\",\"gatewayMac\":\"AA-BB-CC-00-00-07\"}",
            "Delivery Optimization GroupId set to 00063065-0000-00a8-0101-aabbcc000007 (gateway 192.168.1.1)"));

        var plan = Plan(Source(rows), replacements: new[] { TenantDomain });

        Assert.True(plan.IsClean, Report(plan));
        foreach (var text in plan.Rows.SelectMany(r => r.Values.Values).Select(v => v?.ToString() ?? string.Empty))
        {
            foreach (var source in new[] { "AABBCC00006F", "AABBCC000007", "AA-BB-CC-00-00-07" })
                Assert.DoesNotContain(source, text, StringComparison.OrdinalIgnoreCase);
        }
        var groupIdEvent = plan.Rows.Single(r => r.GetString("EventType") == "do_group_id_auto_set");
        var data = JsonNode.Parse(groupIdEvent.GetString("DataJson")!)!;
        var gateway = data["gatewayMac"]!.GetValue<string>();
        var groupId = data["groupId"]!.GetValue<string>();
        Assert.EndsWith("-" + gateway.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant(), groupId, StringComparison.Ordinal);
        Assert.Contains(groupId, groupIdEvent.GetString("Message"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_guid_column_whose_replacement_is_no_guid_blocks()
    {
        var device = Guid.Parse("eeeeeeee-1111-4000-8000-000000000001");
        var rows = StandardRows();
        rows.Single(r => r.Table == Constants.TableNames.Sessions).Values["EntraDeviceGuid"] = device;

        var plan = Plan(Source(rows), replacements: new[]
        {
            TenantDomain, new SessionCopyReplacement { From = device.ToString("D"), To = "redacted-device" },
        });

        Assert.Contains(plan.Blockers, b => b.Contains("Sessions.EntraDeviceGuid", StringComparison.Ordinal));
    }

    [Fact]
    public void The_fingerprint_follows_everything_the_copy_writes()
    {
        var first = Plan(Source(StandardRows()), replacements: new[] { TenantDomain });
        var again = Plan(Source(StandardRows()), replacements: new[] { TenantDomain });
        var noted = Plan(Source(StandardRows()), note: "demo for the partner call", replacements: new[] { TenantDomain });
        var shifted = Plan(Source(StandardRows()), days: 1, replacements: new[] { TenantDomain });
        var renamed = Plan(Source(StandardRows()), replacements: new[]
        {
            TenantDomain, new SessionCopyReplacement { From = "Springfield", To = "Shelbyville" },
        });

        Assert.Matches("^[0-9a-f]{64}$", first.Fingerprint);
        Assert.Equal(first.Fingerprint, again.Fingerprint);
        Assert.Equal(4, new[] { first, noted, shifted, renamed }.Select(p => p.Fingerprint).Distinct().Count());
        Assert.Equal(2, noted.RowsByTable()[Constants.TableNames.SessionAnnotations]);
    }

    [Fact]
    public void Caller_replacements_override_suggestions_keep_values_and_add_their_own()
    {
        var suggestions = new List<SessionCopySuggestion>
        {
            new(SessionCopyReplacementKinds.Device, "CX-1", "DESKTOP-A"),
            new(SessionCopyReplacementKinds.Domain, "contoso.onmicrosoft.com", null),
            new(SessionCopyReplacementKinds.Person, "jdoe", "leia.organa"),
            new(SessionCopyReplacementKinds.Person, "JDOE", "han.solo"),
        };
        var callers = new List<SessionCopyReplacement>
        {
            new() { From = "cx-1", To = "DESKTOP-B" },
            new() { From = "jdoe", To = "JDoe" },
            new() { From = "Contoso Ltd", To = "Tatooine Ltd" },
        };

        var (replacements, unresolved) = SessionCopyPlanner.Merge(suggestions, callers);

        Assert.Equal(
            new[] { ("device", "CX-1", "DESKTOP-B"), ("manual", "Contoso Ltd", "Tatooine Ltd") },
            replacements.Select(r => (r.Kind!, r.From, r.To)));
        var open = Assert.Single(unresolved);
        Assert.Equal((SessionCopyReplacementKinds.Domain, "contoso.onmicrosoft.com"), (open.Kind, open.Value));
    }

    [Fact]
    public void The_source_comes_from_the_deletion_manifest_with_notes_reported_and_chunks_joined()
    {
        var signal = new TableEntity(EventPartition, "0000000001") { ["SignalKind"] = "esp" };
        foreach (var (part, chunk) in TableStorageChunking.ChunkProperty("PayloadJson", new string('x', 20) + "tail", 12))
            signal[part] = chunk;
        var annotation = new TableEntity(SourceTenant, SourceSession + "_" + AnnotationLanes.Operator)
        {
            ["Lane"] = AnnotationLanes.Operator, ["Verdict"] = "root_cause_confirmed", ["Note"] = "Proxy blocked the ESP",
        };
        var manifest = new DeletionManifest
        {
            TenantId = SourceTenant,
            SessionId = SourceSession,
            Steps =
            {
                Step(1, Constants.TableNames.Events, new TableEntity(EventPartition, EventRowKey(1, Started)) { ["EventType"] = "x" }),
                Step(7, Constants.TableNames.Signals, signal),
                Step(12, Constants.TableNames.SessionAnnotations, annotation),
                new DeletionStep
                {
                    Order = 15, Step = DeletionStepNames.SoftwareInventoryDecrement, Class = DeletionStepClass.Aggregate,
                    Decrements = new List<DeletionDecrementKey> { new() { Vendor = "microsoft", Name = "edge", Version = "120.0" } },
                },
                Step(17, Constants.TableNames.SessionTenantLookup, new TableEntity(SourceSession, "tenant") { ["TenantId"] = SourceTenant }),
                new DeletionStep
                {
                    Order = 18, Step = DeletionStepNames.Tombstone, Class = DeletionStepClass.Final,
                    Rows =
                    {
                        Dump(new TableEntity(SourceTenant, RowKeyCodec.InvertedTicks(Started) + "_" + SourceSession), Constants.TableNames.SessionsIndex),
                        Dump(new TableEntity(SourceTenant, SourceSession) { ["StartedAt"] = Started }),
                    },
                },
                Step(99, "FutureTable", new TableEntity(SourceTenant, SourceSession)),
            },
        };

        var source = SessionCopySource.FromManifest(manifest);

        Assert.Equal(
            new[] { Constants.TableNames.Events, Constants.TableNames.Signals, Constants.TableNames.SessionsIndex, Constants.TableNames.Sessions },
            source.Rows.Select(r => r.Table));
        Assert.Equal(new[] { "operator: [root_cause_confirmed] Proxy blocked the ESP" }, source.SourceNotes);
        Assert.Equal(new[] { "FutureTable" }, source.UnknownTables);
        Assert.Equal("edge", Assert.Single(source.InventoryKeys).Name);
        Assert.Equal(Started, source.SessionRow!.Values["StartedAt"]);

        var joined = source.Rows.Single(r => r.Table == Constants.TableNames.Signals);
        Assert.Equal(new string('x', 20) + "tail", joined.GetString("PayloadJson"));
        Assert.Contains("PayloadJson", joined.ChunkedColumns);
        Assert.DoesNotContain(joined.Values.Keys, k => k.StartsWith("PayloadJson_", StringComparison.Ordinal));
    }

    [Fact]
    public void A_value_across_a_chunk_boundary_is_replaced_and_written_back_in_chunks()
    {
        // "jdoe@contoso.com" starts six characters before the first chunk ends.
        var payload = new string('x', TableStorageChunking.MaxPropertyChars - 7) + " jdoe@contoso.com " + new string('y', 15_000);
        var signal = new TableEntity(EventPartition, "0000000001");
        foreach (var (part, chunk) in TableStorageChunking.ChunkProperty("PayloadJson", payload))
            signal[part] = chunk;
        Assert.True(signal.ContainsKey("PayloadJson_1"));

        var rows = StandardRows();
        rows.Add(SessionCopyRow.FromDump(Constants.TableNames.Signals, TableEntityDumpConverter.MapEntityToDump(signal)));
        var plan = Plan(Source(rows), replacements: new[] { TenantDomain });

        Assert.True(plan.IsClean, Report(plan));
        var entity = plan.Rows.Single(r => r.Table == Constants.TableNames.Signals).ToEntity();
        Assert.True(entity.ContainsKey("PayloadJson_ChunkCount"));
        var written = TableStorageChunking.ReassembleProperty(entity, "PayloadJson")!;
        Assert.DoesNotContain("jdoe", written, StringComparison.Ordinal);
        Assert.Contains("@tatooine.example", written, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- fixture

    private static SessionCopyPlan Plan(
        SessionCopySource source,
        bool scrub = true,
        int days = 0,
        bool allowFuture = false,
        SessionCopyGeo? geo = null,
        string? note = null,
        IReadOnlyList<SessionCopyReplacement>? replacements = null,
        string? sourceOrganization = null,
        string? targetOrganization = null)
        => SessionCopyPlanner.Build(new SessionCopyPlanInput
        {
            Source = source,
            TargetTenantId = TargetTenant,
            SourceDomain = "contoso.com",
            TargetDomain = "tatooine.example",
            SourceOrganizationName = sourceOrganization,
            TargetOrganizationName = targetOrganization,
            NewSessionId = NewSession,
            Scrub = scrub,
            TimeShiftDays = days,
            AllowFuture = allowFuture,
            Geo = geo,
            Note = note,
            Replacements = replacements ?? Array.Empty<SessionCopyReplacement>(),
            NamePool = SessionIdentityScanner.BuiltInNamePool,
            NowUtc = Now,
        });

    private static SessionCopySource Source(List<SessionCopyRow> rows, List<DeletionDecrementKey>? keys = null, List<string>? unknown = null)
        => new()
        {
            TenantId = SourceTenant,
            SessionId = SourceSession,
            Rows = rows,
            InventoryKeys = keys ?? new List<DeletionDecrementKey>(),
            SourceNotes = new List<string>(),
            UnknownTables = unknown ?? new List<string>(),
        };

    private static List<SessionCopyRow> StandardRows()
    {
        var indexRowKey = RowKeyCodec.InvertedTicks(Started) + "_" + SourceSession;
        return new List<SessionCopyRow>
        {
            Event(1, Started.AddMinutes(1), "autopilot_profile",
                "{\"CloudAssignedTenantDomain\":\"contoso.onmicrosoft.com\",\"CloudAssignedDeviceName\":\"CX-%SERIAL%\"}",
                "Autopilot profile for jdoe@contoso.com"),
            Event(2, Started.AddMinutes(2), "device_location",
                "{\"city\":\"Springfield\",\"region\":\"Oregon\",\"country\":\"US\",\"loc\":\"44.0462,-123.022\",\"asn\":\"AS64500\",\"asOrg\":\"Example Net\",\"source\":\"ipinfo\"}",
                "Device location: Springfield, Oregon, US (via ipinfo, network AS64500 Example Net)"),
            Row(Constants.TableNames.EventSessionIndex, SourceTenant, SourceSession,
                ("LastIngestAt", Started.AddHours(1)), ("EventCount", 2), ("InventoryDecremented", true)),
            Row(Constants.TableNames.EventTypeIndex, SourceTenant + "_autopilot_profile",
                RowKeyCodec.InvertedTicks(Started.AddMinutes(1)) + "_" + SourceSession, ("SessionId", SourceSession)),
            Row(Constants.TableNames.SessionInventoryContributions, SourceTenant, SourceSession,
                ("SoftwareKeysJson", "[]"), ("IsCompressed", false), ("KeyCount", 0), ("CountedAt", Started)),
            Row(Constants.TableNames.SessionsIndex, SourceTenant, indexRowKey,
                ("SessionId", SourceSession), ("DeviceName", "CX-LAPTOP-0042"), ("StartedAt", Started), ("GeoAsn", "AS64500"),
                ("PendingActionsJson", "[]")),
            Row(Constants.TableNames.Sessions, SourceTenant, SourceSession,
                ("TenantId", SourceTenant), ("SessionId", SourceSession), ("TenantGuid", Guid.Parse(SourceTenant)),
                ("DeviceName", "CX-LAPTOP-0042"), ("SerialNumber", "5CG1234XYZ"), ("Status", "Succeeded"),
                ("StartedAt", Started), ("CompletedAt", Started.AddHours(1)), ("LastEventAt", Started.AddHours(1)),
                ("LastIngestAt", Started.AddHours(1)), ("IndexRowKey", indexRowKey), ("GeoCity", "Springfield"),
                ("GeoAsn", "AS64500"), ("GeoAsOrg", "Example Net"), ("DeletionState", "None"),
                ("DiagnosticsBlobName", "diagnostics.zip"), ("OwnerUpn", "jdoe@contoso.com")),
        };
    }

    private static SessionCopyRow Event(int sequence, DateTime at, string type, string data, string message)
        => Row(Constants.TableNames.Events, EventPartition, EventRowKey(sequence, at),
            ("EventId", EventId(sequence)), ("SessionId", SourceSession), ("TenantId", SourceTenant), ("OccurredUtc", at),
            ("EventType", type), ("DataJson", data), ("Message", message), ("Source", "Agent"), ("Sequence", (long)sequence));

    private static string EventId(int sequence) => "eeeeeeee-0000-4000-8000-" + sequence.ToString("D12", CultureInfo.InvariantCulture);

    private static string EventRowKey(int sequence, DateTime at)
        => at.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "_" + sequence.ToString("D10", CultureInfo.InvariantCulture);

    private static SessionCopyRow Row(string table, string pk, string rk, params (string Column, object? Value)[] values)
    {
        var row = new SessionCopyRow(table, pk, rk);
        foreach (var (column, value) in values)
            row.Values[column] = value;
        return row;
    }

    private static SessionCopyRow Single(SessionCopyPlan plan, string table) => plan.Rows.Single(r => r.Table == table);

    private static DeletionStep Step(int order, string table, TableEntity entity)
        => new() { Order = order, Table = table, Class = DeletionStepClass.PkRkExact, RowCount = 1, Rows = { Dump(entity) } };

    private static DeletionRowDump Dump(TableEntity entity, string? table = null)
    {
        var dump = TableEntityDumpConverter.MapEntityToDump(entity);
        dump.Table = table;
        return dump;
    }

    private static string Report(SessionCopyPlan plan)
        => "blockers: " + string.Join(" | ", plan.Blockers)
           + "; unresolved: " + string.Join(", ", plan.Unresolved.Select(u => u.Kind + "=" + u.Value))
           + "; leaks: " + string.Join(", ", plan.Leaks.Select(l => l.Table + "." + l.Column + "=" + l.Value));
}
