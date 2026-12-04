using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using static AutopilotMonitor.Functions.Services.AiClientRefusalMaintenance;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The maintenance task that tells the operator about AI clients the MCP sign-in turned away: what its one query
/// reads (only fields the MCP server writes — tests/fixtures/mcp-log-lines, proven on the MCP side by
/// usage-log-fields.test.ts — and only the reason "host"), one event and one bell per new host, nothing twice in
/// 30 days, one summary instead of many events, and the honest outcomes of D-460: nothing is written when the
/// query or the read of the earlier events fails. The ops event service is the real one over a table that
/// remembers, so the events the task wrote are what the next run finds.
/// </summary>
public class AiClientRefusalMaintenanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Columns = { "host", "attempts", "firstSeen", "lastSeen", "paths", "stages", "clients" };
    private const string HostA = "one.ai-client-test.autopilotmonitor.com";
    private const string NameAsSent = "Totally *trustworthy* Assistant";

    private readonly TestTimeProvider _time = new(Now);
    private readonly List<OpsEventEntry> _events = new();
    private readonly List<(string Type, string Title, string Message, string? Href)> _bells = new();
    private readonly List<(string Query, string Timespan)> _asked = new();
    private readonly Mock<IOpsEventRepository> _repo = new();
    private readonly Mock<LogQueryExecutor> _executor = new(null!, null!);
    private readonly MaintenanceTaskReporter _report = new();
    private LogQueryOutcome _outcome = Answer();
    private bool _saveFails;
    private bool _readFails;

    public AiClientRefusalMaintenanceTests()
    {
        _repo.Setup(r => r.SaveOpsEventAsync(It.IsAny<OpsEventEntry>()))
            .Returns<OpsEventEntry>(entry =>
            {
                if (_saveFails) throw new InvalidOperationException("table storage is down");
                // The table stamps the id; the test clock stands in for the wall clock the service reads.
                entry.Id = $"{entry.Category}_{_events.Count + 1:D4}";
                entry.Timestamp = _time.GetUtcNow().UtcDateTime;
                // And it keeps this much of the text (TableOpsEventRepository), which is what a later run reads back.
                entry.Message = entry.Message.Length > 512 ? entry.Message[..512] : entry.Message;
                entry.Details = entry.Details is { Length: > 4096 } details ? details[..4096] : entry.Details;
                _events.Add(entry);
                return Task.CompletedTask;
            });
        _repo.Setup(r => r.GetOpsEventsAsync(It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<OpsEventQueryFilters?>()))
            .Returns<string?, DateTime?, DateTime?, OpsEventQueryFilters?>((category, from, to, filters) =>
            {
                if (_readFails) throw new InvalidOperationException("table storage is down");
                return Task.FromResult(_events
                    .Where(e => e.Category == category && e.EventType == filters?.EventType)
                    .Where(e => e.Timestamp >= from && (to == null || e.Timestamp < to))
                    .ToList());
            });
        _executor.Setup(x => x.ExecuteAsync(It.IsAny<LogQuerySource>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns<LogQuerySource, string, string, int>((_, query, timespan, _) =>
            {
                _asked.Add((query, timespan));
                return Task.FromResult(_outcome);
            });
    }

    private AiClientRefusalMaintenance Sut(bool workspaceConfigured = true)
    {
        var settings = new Dictionary<string, string?>();
        if (workspaceConfigured)
            settings[LogQuerySourceCatalog.McpWorkspaceIdSetting] = "00000000-0000-0000-0000-00000000000a";
        var sources = new LogQuerySourceCatalog(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        var adminConfig = new Mock<AdminConfigurationService>(
            Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()))
        { CallBase = false };
        var opsEvents = new OpsEventService(_repo.Object, NullLogger<OpsEventService>.Instance, TestNotifications.InertOpsAlertDispatch(adminConfig.Object));

        var bell = new Mock<GlobalNotificationService>(
            Mock.Of<INotificationRepository>(), new FakeSignalRNotificationService(), NullLogger<GlobalNotificationService>.Instance);
        bell.Setup(b => b.CreateNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<string, string, string, string?>((type, title, message, href) => _bells.Add((type, title, message, href)))
            .Returns(Task.CompletedTask);

        return new AiClientRefusalMaintenance(
            sources, _executor.Object, _repo.Object, opsEvents, bell.Object, NullLogger<AiClientRefusalMaintenance>.Instance, _time);
    }

    private static object?[] Row(string host, int attempts = 3, object? clients = null)
        => new object?[]
        {
            host, attempts, "2026-12-09T08:00:00Z", "2026-12-10T09:30:00Z",
            new[] { "/oauth/callback" }, new[] { "register", "authorize" }, clients ?? new[] { NameAsSent },
        };

    private static LogQueryOutcome Answer(params object?[][] rows) => new() { Tables = new[] { KqlTables.Of(Columns, rows) } };

    private static string[] Hosts(int count) => Enumerable.Range(1, count).Select(i => $"host{i:D2}.ai-client-test.autopilotmonitor.com").ToArray();

    private static JsonElement Details(OpsEventEntry entry) => JsonDocument.Parse(entry.Details!).RootElement;

    // ── The query ──

    [Fact]
    public void The_query_reads_only_what_the_server_writes_and_only_the_reason_host()
    {
        var query = Query(Now.UtcDateTime.AddDays(-2), Now.UtcDateTime);

        using var contract = JsonDocument.Parse(File.ReadAllText(TestRepository.Path("tests", "fixtures", "mcp-log-lines", "fields.json")));
        Assert.Equal(RefusalLinePrefix, contract.RootElement.GetProperty("prefixes").GetProperty("oauth_redirect_refused").GetString());
        var written = contract.RootElement.GetProperty("fields").GetProperty("oauth_redirect_refused").EnumerateArray().Select(f => f.GetString()!).ToHashSet();
        var read = Regex.Matches(query, @"\bd\.(\w+)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(new[] { "client", "host", "path", "reason", "stage" }, read.OrderBy(f => f, StringComparer.Ordinal));
        Assert.Subset(written, read);

        // By its start, never by "has": a query text that names the line shows up inside other log lines.
        Assert.Contains($"| where Log_s startswith '{RefusalLinePrefix}'", query);
        Assert.DoesNotContain("Log_s has", query);
        // "host" is the one reason that means an address on no list; a known address with a query or a port is not news.
        Assert.Contains("| where tostring(d.reason) == 'host'", query);
        Assert.Contains("| where isnotempty(host)", query);
        Assert.Contains("TimeGenerated >= datetime(2026-12-08T10:00:00Z) and TimeGenerated < datetime(2026-12-10T10:00:00Z)", query);
        // One more than a run reads, the hosts tried most often first. Sorted and then taken: the log store
        // refuses a top with a second sort expression as a syntax error, and with it the whole run.
        Assert.Contains("| sort by attempts desc, lastSeen desc", query);
        Assert.EndsWith("| take 51", query);
        Assert.DoesNotContain("| top ", query);
        Assert.Contains("paths = make_set(tostring(d.path), 3), stages = make_set(tostring(d.stage), 4), clients = make_set(tostring(d.client), 5) by host", query);
    }

    [Fact]
    public async Task A_run_asks_for_the_last_two_days()
    {
        await Sut().RunAsync(_report);

        var asked = Assert.Single(_asked);
        Assert.Equal(Query(Now.UtcDateTime.AddDays(-2), Now.UtcDateTime), asked.Query);
        Assert.Equal("P3D", asked.Timespan);
        Assert.Empty(_events);
        Assert.Equal("hosts refused 0", _report.Summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dynamic_cell_reads_the_same_as_an_array_and_as_a_string(bool asString)
    {
        var names = new[] { "First Assistant", "Second Assistant" };
        object cell = asString ? JsonSerializer.Serialize(names) : names;

        var host = Assert.Single(Parse(KqlTables.Of(Columns, Row(HostA, 7, cell))));

        Assert.Equal(names, host.ClientNamesAsSent);
        Assert.Equal(7, host.Attempts);
        Assert.Equal(new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc), host.FirstSeenUtc);
        Assert.Equal(new[] { "register", "authorize" }, host.Stages);
    }

    [Fact]
    public void Names_the_clients_gave_themselves_are_cut_in_number_and_length()
    {
        var names = Enumerable.Range(1, 8).Select(i => new string((char)('a' + i), 150)).ToArray();

        var host = Assert.Single(Parse(KqlTables.Of(Columns, Row(HostA, 1, names))));

        Assert.Equal(5, host.ClientNamesAsSent.Count);
        Assert.All(host.ClientNamesAsSent, name => Assert.Equal(100, name.Length));
    }

    // ── One host ──

    [Fact]
    public async Task A_new_host_gets_one_event_and_one_bell_that_opens_it()
    {
        _outcome = Answer(Row(HostA, 3));

        await Sut().RunAsync(_report);

        var entry = Assert.Single(_events);
        Assert.Equal(OpsEventCategory.Platform, entry.Category);
        Assert.Equal(OpsEventTypes.AiClientSignInRefused, entry.EventType);
        Assert.Equal(OpsEventSeverity.Warning, entry.Severity);
        Assert.Null(entry.TenantId);
        Assert.Equal($"AI client sign-in refused: {HostA}", entry.Message);
        var details = Details(entry);
        Assert.Equal(HostA, details.GetProperty("host").GetString());
        Assert.Equal(3, details.GetProperty("attempts").GetInt64());
        Assert.Equal("/oauth/callback", details.GetProperty("paths")[0].GetString());
        Assert.Equal(new[] { "register", "authorize" }, details.GetProperty("stages").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(new DateTime(2026, 12, 10, 9, 30, 0, DateTimeKind.Utc), details.GetProperty("lastSeenUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(NameAsSent, details.GetProperty("clientNamesAsSent")[0].GetString());

        var bell = Assert.Single(_bells);
        Assert.Equal(BellType, bell.Type);
        Assert.Equal("AI client refused", bell.Title);
        Assert.Equal($"{HostA} · 3 attempts", bell.Message);
        Assert.Equal(Constants.PortalOpsEventPath(entry.Id), bell.Href);
        Assert.Equal("/admin/ops/?eventId=Platform_0001", bell.Href);

        Assert.Equal(0, _report.FailureCount);
        Assert.Equal("hosts refused 1, new 1, events 1", _report.Summary);
    }

    [Fact]
    public async Task Neither_the_message_nor_the_bell_carries_a_name_a_client_gave_itself()
    {
        _outcome = Answer(Row(HostA, 1));

        await Sut().RunAsync(_report);

        // The name is text the client chose; channels render the message, the bell is read at a glance.
        var entry = Assert.Single(_events);
        Assert.DoesNotContain("trustworthy", entry.Message);
        var bell = Assert.Single(_bells);
        Assert.DoesNotContain("trustworthy", bell.Title + bell.Message + bell.Href);
        Assert.Equal($"{HostA} · 1 attempt", bell.Message);
        Assert.Contains("trustworthy", entry.Details!);
    }

    [Fact]
    public async Task A_second_run_tells_nothing_twice()
    {
        _outcome = Answer(Row(HostA));
        var sut = Sut();

        await sut.RunAsync(_report);
        _time.SetUtcNow(Now.AddHours(2));
        var second = new MaintenanceTaskReporter();
        await sut.RunAsync(second);

        Assert.Single(_events);
        Assert.Single(_bells);
        Assert.Equal("hosts refused 1, new 0", second.Summary);
        Assert.Equal(0, second.FailureCount);
    }

    [Fact]
    public async Task A_host_is_told_again_once_its_event_is_older_than_30_days()
    {
        _outcome = Answer(Row(HostA));
        var sut = Sut();
        await sut.RunAsync(_report);

        // The 30 days are written out: a test that reads the constant would follow any value it is given.
        _time.SetUtcNow(Now.AddDays(30).AddMinutes(-1));
        await sut.RunAsync(new MaintenanceTaskReporter());
        Assert.Single(_events);

        _time.SetUtcNow(Now.AddDays(30).AddMinutes(1));
        await sut.RunAsync(new MaintenanceTaskReporter());
        Assert.Equal(2, _events.Count);
        Assert.Equal(2, _bells.Count);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("chat.example.com")]
    [InlineData("example.net")]
    [InlineData("a.b.example.org")]
    [InlineData("assistant.example")]
    [InlineData("assistant.test")]
    [InlineData("assistant.invalid")]
    [InlineData("assistant.localhost")]
    [InlineData("localhost")]
    // Not a hostname the MCP server would name: it never reaches a message.
    [InlineData("ex'ample.autopilotmonitor.com")]
    [InlineData("UPPER.autopilotmonitor.com")]
    [InlineData("two words.autopilotmonitor.com")]
    public async Task Reserved_test_names_and_anything_that_is_no_plain_hostname_are_dropped(string host)
    {
        _outcome = Answer(Row(host));

        await Sut().RunAsync(_report);

        Assert.Empty(_events);
        Assert.Empty(_bells);
        Assert.Equal("hosts refused 0", _report.Summary);
    }

    [Theory]
    [InlineData("notexample.com")]
    [InlineData("example.com.autopilotmonitor.com")]
    [InlineData("test.autopilotmonitor.com")]
    [InlineData("assistant.testing")]
    [InlineData("[2001:db8::1]")]
    public async Task A_name_that_only_resembles_a_reserved_one_is_told(string host)
    {
        _outcome = Answer(Row(host));

        await Sut().RunAsync(_report);

        Assert.Equal(host, Details(Assert.Single(_events)).GetProperty("host").GetString());
    }

    // ── Many hosts ──

    [Fact]
    public async Task Five_new_hosts_get_an_event_each()
    {
        _outcome = Answer(Hosts(5).Select(h => Row(h)).ToArray());

        await Sut().RunAsync(_report);

        Assert.Equal(Hosts(5), _events.Select(e => Details(e).GetProperty("host").GetString()));
        Assert.Equal(5, _bells.Count);
        Assert.Equal("hosts refused 5, new 5, events 5", _report.Summary);
    }

    [Fact]
    public async Task The_sixth_new_host_turns_the_run_into_one_summary()
    {
        _outcome = Answer(Hosts(6).Select(h => Row(h)).ToArray());

        await Sut().RunAsync(_report);

        var entry = Assert.Single(_events);
        Assert.Equal("AI client sign-ins refused: 6 new callback hosts", entry.Message);
        Assert.Single(_bells);
        Assert.Equal("hosts refused 6, new 6, summaries 1", _report.Summary);
    }

    [Fact]
    public async Task More_new_hosts_than_that_arrive_as_one_summary()
    {
        var hosts = Hosts(12);
        _outcome = Answer(hosts.Select(h => Row(h)).ToArray());

        await Sut().RunAsync(_report);

        var entry = Assert.Single(_events);
        Assert.Equal(OpsEventTypes.AiClientSignInRefused, entry.EventType);
        Assert.Equal(OpsEventSeverity.Warning, entry.Severity);
        Assert.Equal("AI client sign-ins refused: 12 new callback hosts", entry.Message);
        var details = Details(entry);
        Assert.False(details.TryGetProperty("host", out _));
        Assert.Equal(12, details.GetProperty("hostCount").GetInt32());
        Assert.False(details.GetProperty("more").GetBoolean());
        // The first ones the query returned: the hosts tried most often.
        Assert.Equal(hosts.Take(10), details.GetProperty("hosts").EnumerateArray().Select(h => h.GetString()));

        var bell = Assert.Single(_bells);
        Assert.Equal("AI clients refused", bell.Title);
        Assert.Equal("12 new callback hosts", bell.Message);
        Assert.Equal(Constants.PortalOpsEventPath(entry.Id), bell.Href);
        Assert.Equal("hosts refused 12, new 12, summaries 1", _report.Summary);
    }

    [Fact]
    public async Task A_second_flood_within_a_day_is_held_back_and_told_again_the_day_after()
    {
        _outcome = Answer(Hosts(8).Select(h => Row(h)).ToArray());
        var sut = Sut();
        await sut.RunAsync(_report);

        _time.SetUtcNow(Now.AddHours(24).AddMinutes(-1));
        var held = new MaintenanceTaskReporter();
        await sut.RunAsync(held);
        Assert.Single(_events);
        Assert.Single(_bells);
        Assert.Equal("hosts refused 8, new 8, held back by the daily summary 8", held.Summary);
        // Held back on purpose is no failure: three partial runs in a row would raise an error of their own.
        Assert.Equal(0, held.FailureCount);

        _time.SetUtcNow(Now.AddHours(24).AddMinutes(1));
        await sut.RunAsync(new MaintenanceTaskReporter());
        Assert.Equal(2, _events.Count);
        Assert.Equal(2, _bells.Count);
    }

    [Fact]
    public async Task A_summary_does_not_stand_for_its_hosts_one_left_alone_later_gets_its_own_event()
    {
        var hosts = Hosts(8);
        _outcome = Answer(hosts.Select(h => Row(h)).ToArray());
        var sut = Sut();
        await sut.RunAsync(_report);

        // The flood is over; one of its hosts keeps trying.
        _outcome = Answer(Row(hosts[2]));
        _time.SetUtcNow(Now.AddHours(2));
        await sut.RunAsync(new MaintenanceTaskReporter());

        Assert.Equal(2, _events.Count);
        Assert.Equal(hosts[2], Details(_events[1]).GetProperty("host").GetString());
    }

    [Fact]
    public async Task Hosts_already_told_do_not_count_towards_a_flood()
    {
        var hosts = Hosts(8);
        _outcome = Answer(hosts.Take(4).Select(h => Row(h)).ToArray());
        var sut = Sut();
        await sut.RunAsync(_report);
        Assert.Equal(4, _events.Count);

        // Eight refused now, four of them new: still one event each.
        _outcome = Answer(hosts.Select(h => Row(h)).ToArray());
        _time.SetUtcNow(Now.AddHours(2));
        var second = new MaintenanceTaskReporter();
        await sut.RunAsync(second);

        Assert.Equal(hosts, _events.Select(e => Details(e).GetProperty("host").GetString()));
        Assert.Equal("hosts refused 8, new 4, events 4", second.Summary);
    }

    [Fact]
    public async Task More_hosts_in_the_log_than_a_run_reads_are_named_as_such()
    {
        _outcome = Answer(Hosts(51).Select(h => Row(h)).ToArray());

        await Sut().RunAsync(_report);

        var entry = Assert.Single(_events);
        Assert.Equal("AI client sign-ins refused: 50 or more new callback hosts", entry.Message);
        Assert.True(Details(entry).GetProperty("more").GetBoolean());
        Assert.Equal(50, Details(entry).GetProperty("hostCount").GetInt32());
        Assert.Equal("50 or more new callback hosts", Assert.Single(_bells).Message);
    }

    // ── Honest outcomes (D-460) ──

    [Fact]
    public async Task Without_a_workspace_the_task_is_skipped_and_asks_nothing()
    {
        await Sut(workspaceConfigured: false).RunAsync(_report);

        Assert.Equal($"{LogQuerySourceCatalog.McpWorkspaceIdSetting} not configured", _report.SkipReason);
        Assert.Empty(_asked);
        _repo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_query_the_store_refuses_fails_the_task_and_writes_nothing()
    {
        _outcome = new LogQueryOutcome
        {
            UpstreamStatus = HttpStatusCode.BadRequest,
            UpstreamBody = """{"error":{"code":"BadArgumentError","message":"The request had some invalid properties"}}""",
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Sut().RunAsync(_report));

        Assert.Equal("MCP log query failed: 400 BadArgumentError The request had some invalid properties", ex.Message);
        Assert.Empty(_events);
        Assert.Empty(_bells);
        _repo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_query_that_runs_out_of_its_budget_fails_the_task()
    {
        _executor.Setup(x => x.ExecuteAsync(It.IsAny<LogQuerySource>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => Sut().RunAsync(_report));

        Assert.Empty(_events);
        Assert.Empty(_bells);
    }

    [Fact]
    public async Task Without_the_events_already_written_nothing_new_is_written()
    {
        _outcome = Answer(Row(HostA));
        _readFails = true;

        // Blind, every run would tell the same host again.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Sut().RunAsync(_report));

        Assert.Equal("table storage is down", ex.Message);
        Assert.Empty(_events);
        Assert.Empty(_bells);
    }

    [Fact]
    public async Task A_result_the_store_cut_short_is_still_told_and_leaves_the_task_due()
    {
        _outcome = new LogQueryOutcome { Tables = new[] { KqlTables.Of(Columns, Row(HostA)) }, PartialReason = "PartialError: query hit a limit" };

        await Sut().RunAsync(_report);

        Assert.Single(_events);
        Assert.Single(_bells);
        Assert.Equal(1, _report.FailureCount);
        Assert.Contains("log query cut short: PartialError: query hit a limit", _report.Summary);
    }

    [Fact]
    public async Task An_event_that_could_not_be_written_rings_no_bell_and_the_next_run_tries_again()
    {
        _outcome = Answer(Row(HostA));
        var sut = Sut();
        _saveFails = true;

        await sut.RunAsync(_report);

        Assert.Empty(_events);
        Assert.Empty(_bells);
        Assert.Equal(1, _report.FailureCount);
        Assert.Contains($"event for {HostA} not written", _report.Summary);
        Assert.Contains("events 0", _report.Summary);

        _saveFails = false;
        var second = new MaintenanceTaskReporter();
        await sut.RunAsync(second);

        Assert.Single(_events);
        Assert.Single(_bells);
        Assert.Equal(0, second.FailureCount);
    }

    [Fact]
    public async Task A_summary_that_could_not_be_written_rings_no_bell_and_leaves_the_task_due()
    {
        _outcome = Answer(Hosts(8).Select(h => Row(h)).ToArray());
        _saveFails = true;

        await Sut().RunAsync(_report);

        Assert.Empty(_bells);
        Assert.Equal(1, _report.FailureCount);
        Assert.Contains("summary event not written", _report.Summary);
    }

    // ── Text an anonymous caller chose ──

    private const string LongestHost =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb."
        + "ccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc.ddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

    [Theory]
    [InlineData("\"")]   // ASCII, and still six characters in the JSON form
    [InlineData("<")]
    [InlineData("豆")]    // every character outside ASCII takes six
    [InlineData("😀")]   // two UTF-16 units, twelve characters
    public async Task Names_whose_JSON_form_is_many_times_their_length_do_not_cost_the_task_its_memory(string filler)
    {
        // The table keeps 4,096 characters of the details. An event cut there no longer parses, and its host
        // would be told again on every run: anybody could have the operator told every two hours.
        Assert.Equal(253, LongestHost.Length);
        var names = Enumerable.Range(0, 9).Select(i => string.Concat(Enumerable.Repeat(filler, 300)) + i).ToArray();
        _outcome = Answer(new object?[]
        {
            LongestHost, 123456, "2026-12-09T08:00:00Z", "2026-12-10T09:30:00Z",
            Enumerable.Range(0, 9).Select(i => new string((char)('p' + i), 600)).ToArray(),
            Enumerable.Range(0, 9).Select(i => new string((char)('s' + i % 5), 80)).ToArray(),
            names,
        });
        var sut = Sut();
        await sut.RunAsync(_report);
        _time.SetUtcNow(Now.AddHours(2));
        await sut.RunAsync(new MaintenanceTaskReporter());

        var single = Assert.Single(_events);
        Assert.InRange(single.Details!.Length, 1, 3000);
        Assert.Equal((LongestHost, false), SubjectOf(single.Details));
        Assert.Single(_bells);
        Assert.Equal(0, _report.FailureCount);

        // Each list on its own: what the log holds decides neither how many values an event carries nor how long they are.
        var details = Details(single);
        static string[] List(JsonElement d, string key) => d.GetProperty(key).EnumerateArray().Select(v => v.GetString()!).ToArray();
        Assert.Equal(3, List(details, "paths").Length);
        Assert.All(List(details, "paths"), path => Assert.Equal(200, path.Length));
        Assert.Equal(4, List(details, "stages").Length);
        Assert.All(List(details, "stages"), stage => Assert.Equal(20, stage.Length));
        Assert.Equal(5, List(details, "clientNamesAsSent").Length);
        Assert.All(List(details, "clientNamesAsSent"), name => Assert.InRange(JsonSerializer.Serialize(name).Length, 150, 202));
    }

    [Fact]
    public async Task A_name_that_is_no_well_formed_text_fails_nothing()
    {
        // JSON can carry half a surrogate pair as an escape, and a client can send one.
        using var cell = JsonDocument.Parse("""["Fine Assistant","half \ud83d","\udc00 other half"]""");
        _outcome = Answer(Row(HostA, clients: cell.RootElement.Clone()));
        var sut = Sut();
        await sut.RunAsync(_report);
        _time.SetUtcNow(Now.AddHours(2));
        await sut.RunAsync(new MaintenanceTaskReporter());

        var entry = Assert.Single(_events);
        Assert.Equal(0, _report.FailureCount);
        Assert.Contains("Fine Assistant", Details(entry).GetProperty("clientNamesAsSent").EnumerateArray().Select(n => n.GetString()));
    }

    [Fact]
    public async Task A_cut_never_leaves_half_a_character_behind()
    {
        _outcome = Answer(Row(HostA, clients: new[] { new string('a', 99) + "😀" }));
        var sut = Sut();
        await sut.RunAsync(_report);
        _time.SetUtcNow(Now.AddHours(2));
        await sut.RunAsync(new MaintenanceTaskReporter());

        var entry = Assert.Single(_events);
        Assert.Equal(new string('a', 99), Assert.Single(Details(entry).GetProperty("clientNamesAsSent").EnumerateArray()).GetString());
        Assert.Equal(0, _report.FailureCount);
    }

    // ── The events are the task's memory ──

    [Fact]
    public async Task The_largest_events_stay_far_below_what_the_table_keeps_and_read_back()
    {
        // The table cuts details at 4,096 characters; a cut event would no longer parse and its host would be told again.
        var longest = new string('a', 63) + "." + new string('b', 63) + "." + new string('c', 63) + "." + new string('d', 61);
        Assert.Equal(253, longest.Length);
        var row = new object?[]
        {
            longest, 123456, "2026-12-09T08:00:00Z", "2026-12-10T09:30:00Z",
            Enumerable.Repeat(new string('p', 203), 3).ToArray(),
            new[] { "register", "authorize", "callback", "token" },
            Enumerable.Range(0, 9).Select(i => new string((char)('a' + i), 300)).ToArray(),
        };
        _outcome = Answer(row);
        await Sut().RunAsync(_report);

        var single = Assert.Single(_events);
        Assert.InRange(single.Details!.Length, 1, 2048);
        Assert.Equal((longest, false), SubjectOf(single.Details));

        _events.Clear();
        _outcome = Answer(Enumerable.Range(0, MaxHostsRead).Select(i => Row($"{i:D2}{longest[2..]}")).ToArray());
        await Sut().RunAsync(new MaintenanceTaskReporter());

        var summary = Assert.Single(_events);
        Assert.InRange(summary.Details!.Length, 1, 4000);
        Assert.Equal((null, true), SubjectOf(summary.Details));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"host":"cut off in the mid""")]
    [InlineData("""{"host":42}""")]
    [InlineData("""{"something":"else"}""")]
    public void Details_that_say_neither_host_nor_summary_are_neither(string? details)
        => Assert.Equal((null, false), SubjectOf(details));
}
