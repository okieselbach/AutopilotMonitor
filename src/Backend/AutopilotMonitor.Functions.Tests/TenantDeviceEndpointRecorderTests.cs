using System.Text.Json;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Functions.Ingest;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// <see cref="TenantDeviceEndpointRecorder"/>: what a session registration and what an upload make of the endpoint
/// row of a tenant. The <c>endpoint_fallback</c> event is given in the wire shape of the agent (names as the agent's
/// own test of its emitter pins them) and read back by the reader of the ingest, so the keys the recorder looks up
/// are the ones on the wire.
/// </summary>
public class TenantDeviceEndpointRecorderTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Session = "11111111-1111-4111-8111-111111111111";

    private const string Preferred = "devices.example.net";
    private const string Fallback = "fallback.example.net";
    private const string Version = "2.0.1600";

    private static readonly DateTime At = new(2026, 12, 13, 5, 0, 30, DateTimeKind.Utc);

    private sealed record Row(string TenantId, string Host, DateTime SeenAtUtc, string? AgentVersion, string? FallbackReason);

    private sealed class Rig
    {
        public List<Row> Rows { get; } = new();
        public CapturingLogger<TenantDeviceEndpointRecorder> Log { get; } = new();
        public TenantDeviceEndpointRecorder Recorder { get; }

        /// <param name="write">What the store does with a row; nothing by default.</param>
        public Rig(Func<Task>? write = null)
        {
            var repo = new Mock<IMetricsRepository>();
            repo.Setup(r => r.RecordTenantDeviceEndpointAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .Returns((string tenantId, string host, DateTime seenAtUtc, string? agentVersion, string? fallbackReason) =>
                {
                    Rows.Add(new Row(tenantId, host, seenAtUtc, agentVersion, fallbackReason));
                    return write?.Invoke() ?? Task.CompletedTask;
                });
            Recorder = new TenantDeviceEndpointRecorder(repo.Object, Log);
        }
    }

    // ------------------------------------------------------------ the events of an upload

    /// <summary>The body of an event as the agent serialises it; <paramref name="data"/> is its Data bag.</summary>
    private static string EventPayload(string eventType, object data) => JsonSerializer.Serialize(new
    {
        EventId = Guid.NewGuid().ToString(),
        SessionId = Session,
        TenantId = Tenant,
        Timestamp = "2026-12-13T05:00:30Z",
        EventType = eventType,
        Severity = 2,
        Source = "Agent",
        ImmediateUpload = true,
        Message = "sample",
        Data = data,
        Sequence = 1,
    });

    private static string AgentStarted() => EventPayload("agent_started", new { agentVersion = Version });

    /// <summary>The notice of an agent that left its preferred address for <paramref name="movedTo"/>.</summary>
    private static string Notice(object? reason, object? movedTo) => EventPayload("endpoint_fallback", new Dictionary<string, object?>
    {
        ["reason"] = reason,
        ["phase"] = "startup",
        ["preferredEndpoint"] = Preferred,
        ["fallbackEndpoint"] = movedTo,
        ["switchedAtUtc"] = "2026-12-13T05:00:00.0000000Z",
    });

    /// <summary>The events of an upload with these bodies, as the ingest hands them on.</summary>
    private static IReadOnlyList<EnrollmentEvent> Read(params string[] payloads)
    {
        var items = payloads.Select((payload, i) => new TelemetryItemDto
        {
            Kind = TelemetryItemKind.Event.ToString(),
            PartitionKey = $"{Tenant}_{Session}",
            RowKey = $"rk-{i + 1}",
            TelemetryItemId = i + 1,
            SessionTraceOrdinal = i + 1,
            PayloadJson = payload,
            EnqueuedAtUtc = At,
        }).ToList();

        var batch = IngestTelemetryFunction.PartitionBatch(items, Tenant, Session);

        Assert.Empty(batch.Rejected);
        Assert.Equal(payloads.Length, batch.Events.Count);
        return batch.Events;
    }

    // ------------------------------------------------------------ a session registration

    [Fact]
    public async Task A_registration_notes_the_address_the_version_and_why_the_device_is_there()
    {
        var rig = new Rig();
        var before = DateTime.UtcNow;

        await rig.Recorder.RecordRegistrationAsync(Tenant, Fallback, Version, "dns");

        var row = Assert.Single(rig.Rows);
        Assert.Equal(Tenant, row.TenantId);
        Assert.Equal(Fallback, row.Host);
        Assert.Equal(Version, row.AgentVersion);
        Assert.Equal("dns", row.FallbackReason);
        Assert.Equal(DateTimeKind.Utc, row.SeenAtUtc.Kind);
        Assert.InRange(row.SeenAtUtc, before, DateTime.UtcNow);
        Assert.Empty(rig.Log.Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    // No address answered at start: the run is where every earlier agent reported to. Seen, but no finding.
    [InlineData("unreachable")]
    public async Task A_registration_without_a_finding_notes_the_address_only(string? reason)
    {
        var rig = new Rig();

        await rig.Recorder.RecordRegistrationAsync(Tenant, Preferred, Version, reason);

        var row = Assert.Single(rig.Rows);
        Assert.Equal(Preferred, row.Host);
        Assert.Equal(Version, row.AgentVersion);
        Assert.Null(row.FallbackReason);
    }

    public static TheoryData<string?> NotAHostName() => new()
    {
        null,
        "",
        " ",
        "Devices.Example.NET",
        "devices.example.net/api",
        "devices.example.net:443",
        "-devices.example.net",
        "devices.example.net.",
        "devices example.net",
        "endpoint|devices.example.net",
        "[::1]",
        "devices.example.net\n",
        new string('a', 254),
    };

    [Theory]
    [MemberData(nameof(NotAHostName))]
    public async Task What_is_no_host_name_gets_no_row(string? host)
    {
        var rig = new Rig();

        await rig.Recorder.RecordRegistrationAsync(Tenant, host, Version, "dns");
        // The notice names the same text, so only the shape of the host stands between it and a row.
        await rig.Recorder.RecordUploadAsync(Tenant, host, Version, Read(Notice("dns", host)));

        Assert.Empty(rig.Rows);
        Assert.Empty(rig.Log.Entries);
    }

    public static TheoryData<string> HostNames() => new()
    {
        "a",
        "localhost",
        "127.0.0.1",
        "devices.example.net",
        "x-1.example.net",
        new string('a', 253),
    };

    [Theory]
    [MemberData(nameof(HostNames))]
    public async Task A_host_name_gets_a_row(string host)
    {
        var rig = new Rig();

        await rig.Recorder.RecordRegistrationAsync(Tenant, host, Version, null);
        await rig.Recorder.RecordUploadAsync(Tenant, host, Version, Read(Notice("dns", host)));

        Assert.Equal(new[] { host, host }, rig.Rows.Select(r => r.Host));
        Assert.Equal(new[] { null, "dns" }, rig.Rows.Select(r => r.FallbackReason));
    }

    [Theory]
    [InlineData("2.0.1600", "2.0.1600")]
    [InlineData("  2.0.1600\r\n", "2.0.1600")]
    [InlineData("2.0.1600\u0000-x", "2.0.1600-x")]
    [InlineData("99999999999999999999999999999999-and-more", "99999999999999999999999999999999")]
    // Nothing usable: the row keeps the version it holds instead of taking an empty text.
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("\t\r\n", null)]
    [InlineData("\u0001\u0002", null)]
    public async Task The_agent_version_is_cleaned_before_it_is_stored(string? sent, string? stored)
    {
        var rig = new Rig();

        await rig.Recorder.RecordRegistrationAsync(Tenant, Preferred, sent, null);
        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, sent, Read(Notice("dns", Fallback)));

        Assert.Equal(new[] { stored, stored }, rig.Rows.Select(r => r.AgentVersion));
    }

    // ------------------------------------------------------------ an upload

    [Fact]
    public async Task An_upload_without_the_notice_writes_nothing()
    {
        var rig = new Rig();

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(AgentStarted()));
        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read());

        Assert.Empty(rig.Rows);
    }

    [Fact]
    public async Task An_upload_with_the_notice_for_this_address_stamps_the_fallback()
    {
        var rig = new Rig();
        var before = DateTime.UtcNow;

        await rig.Recorder.RecordUploadAsync(
            Tenant, Fallback, Version, Read(AgentStarted(), Notice("client_certificate_not_received", Fallback)));

        var row = Assert.Single(rig.Rows);
        Assert.Equal(Tenant, row.TenantId);
        Assert.Equal(Fallback, row.Host);
        Assert.Equal(Version, row.AgentVersion);
        Assert.Equal("client_certificate_not_received", row.FallbackReason);
        Assert.InRange(row.SeenAtUtc, before, DateTime.UtcNow);
    }

    [Fact]
    public async Task The_notice_of_another_address_says_nothing_about_this_one()
    {
        var rig = new Rig();

        // The event waited in the spool and travels with a later run over the preferred address.
        await rig.Recorder.RecordUploadAsync(Tenant, Preferred, Version, Read(Notice("dns", Fallback)));

        Assert.Empty(rig.Rows);
    }

    [Fact]
    public async Task The_row_carries_the_host_the_server_saw_never_the_text_of_the_device()
    {
        var rig = new Rig();

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(Notice("dns", "FALLBACK.Example.NET")));

        Assert.Equal(Fallback, Assert.Single(rig.Rows).Host);
    }

    [Theory]
    // No address answered at start: no finding about the preferred one.
    [InlineData("unreachable")]
    [InlineData("NOT A WORD")]
    [InlineData("Dns")]
    [InlineData("")]
    [InlineData("a_reason_word_that_is_longer_than_forty_characters")]
    public async Task A_notice_without_a_usable_finding_writes_nothing(string reason)
    {
        var rig = new Rig();

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(Notice(reason, Fallback)));

        Assert.Empty(rig.Rows);
    }

    [Fact]
    public async Task A_reason_of_forty_characters_is_a_finding()
    {
        var rig = new Rig();
        var reason = "a_reason_word_that_is_as_long_as_allowed";
        Assert.Equal(40, reason.Length);

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(Notice(reason, Fallback)));

        Assert.Equal(reason, Assert.Single(rig.Rows).FallbackReason);
    }

    [Fact]
    public async Task A_notice_whose_values_are_no_texts_writes_nothing()
    {
        var rig = new Rig();

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(
            Notice(5, Fallback),
            Notice(new { word = "dns" }, Fallback),
            Notice(null, Fallback),
            Notice("dns", new[] { Fallback }),
            Notice("dns", null),
            EventPayload("endpoint_fallback", new { reason = "dns" }),
            JsonSerializer.Serialize(new { EventType = "endpoint_fallback", Timestamp = "2026-12-13T05:00:30Z" })));

        Assert.Empty(rig.Rows);
        Assert.Empty(rig.Log.Entries);
    }

    [Fact]
    public async Task The_last_finding_of_an_upload_wins()
    {
        var rig = new Rig();

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(
            Notice("dns", Fallback),
            Notice("timeout", Fallback),
            // Neither a later notice without a finding nor one about another address takes it back.
            Notice("unreachable", Fallback),
            Notice("tls", Preferred)));

        Assert.Equal("timeout", Assert.Single(rig.Rows).FallbackReason);
    }

    [Fact]
    public async Task Only_the_notice_is_read_whatever_other_events_carry()
    {
        var rig = new Rig();

        await rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(
            EventPayload("agent_started", new { reason = "dns", fallbackEndpoint = Fallback })));

        Assert.Empty(rig.Rows);
    }

    // ------------------------------------------------------------ failure

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failing_store_never_reaches_the_caller(bool throwsBeforeTheTask)
    {
        var failure = new InvalidOperationException("table down");
        Func<Task> write = throwsBeforeTheTask ? () => throw failure : () => Task.FromException(failure);
        var rig = new Rig(write);

        var registration = rig.Recorder.RecordRegistrationAsync(Tenant, Fallback, Version, "dns");
        var upload = rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, Read(Notice("dns", Fallback)));
        await Task.WhenAll(registration, upload);

        Assert.True(registration.IsCompletedSuccessfully);
        Assert.True(upload.IsCompletedSuccessfully);
        Assert.Equal(2, rig.Rows.Count);
        Assert.Equal(2, rig.Log.Warnings.Count);
        Assert.All(rig.Log.Warnings, warning =>
        {
            Assert.Contains(Tenant, warning);
            Assert.Contains(Fallback, warning);
        });
    }

    [Fact]
    public async Task Events_that_cannot_be_read_never_reach_the_caller()
    {
        var rig = new Rig();

        var upload = rig.Recorder.RecordUploadAsync(Tenant, Fallback, Version, new EnrollmentEvent[] { null! });
        await upload;

        Assert.True(upload.IsCompletedSuccessfully);
        Assert.Empty(rig.Rows);
        Assert.Single(rig.Log.Warnings);
    }

    // ------------------------------------------------------------ wiring

    [Fact]
    public void The_recorder_is_registered_for_injection()
    {
        // Both device routes take the recorder in their constructor: without the registration the
        // host can build neither, and every session registration and every upload fails.
        var program = File.ReadAllText(TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));

        Assert.Matches($@"\.AddSingleton<(?:[\w.]+\.)?{nameof(TenantDeviceEndpointRecorder)}>\(\)", program);
        Assert.Contains(
            typeof(RegisterSessionFunction).GetConstructors().Single().GetParameters(),
            p => p.ParameterType == typeof(TenantDeviceEndpointRecorder));
        Assert.Contains(
            typeof(IngestTelemetryFunction).GetConstructors().Single().GetParameters(),
            p => p.ParameterType == typeof(TenantDeviceEndpointRecorder));
    }

    [Fact]
    public void The_shared_registration_core_notes_the_address_once_the_session_is_stored()
    {
        // Source-level wiring pin: the certificate route and the bootstrap route both run through
        // ProcessRegisterAsync, and the row names the host the session row carries.
        var source = File.ReadAllText(RegisterSessionStartedAtClampTests.FindSource("Functions/Sessions/RegisterSessionFunction.cs"));
        var core = source.IndexOf("internal async Task<RegisterSessionOutput> ProcessRegisterAsync(", StringComparison.Ordinal);
        var refused = source.IndexOf("\"Failed to store session\"", StringComparison.Ordinal);
        var note = source.IndexOf("_deviceEndpoints.RecordRegistrationAsync(", StringComparison.Ordinal);

        Assert.True(core >= 0 && refused > core && note > refused,
            "RecordRegistrationAsync must be invoked inside ProcessRegisterAsync after the refusal of a failed store.");
        Assert.Matches(
            @"^_deviceEndpoints\.RecordRegistrationAsync\(\s*registration\.TenantId, serverFacts\.DeviceEndpoint, registration\.AgentVersion, registration\.EndpointFallbackReason\);",
            source[note..]);
        Assert.Single(Regex.Matches(source, Regex.Escape("_deviceEndpoints.Record")));
    }

    [Fact]
    public void The_ingest_reads_the_notice_once_the_batch_is_stored()
    {
        // Source-level wiring pin: agent/telemetry and bootstrap/telemetry both run through IngestAsync.
        // The host is read the way the registration reads it, so the row of a move in the middle of a
        // run and the address on the session row are the same text.
        var source = File.ReadAllText(RegisterSessionStartedAtClampTests.FindSource("Functions/Ingest/IngestTelemetryFunction.cs"));
        var stored = source.IndexOf("await PersistItemsAsync(batch, bodyTenantId, sessionId, validation, preFetchedStatus, sentAt);", StringComparison.Ordinal);
        var note = source.IndexOf("_deviceEndpoints.RecordUploadAsync(", StringComparison.Ordinal);

        Assert.True(stored >= 0 && note > stored, "RecordUploadAsync must be invoked after PersistItemsAsync.");
        Assert.Matches(
            @"^_deviceEndpoints\.RecordUploadAsync\(\s*bodyTenantId, RegisterSessionFunction\.RequestHost\(req\), agentVersionHeader, batch\.Events\);",
            source[note..]);
        Assert.Single(Regex.Matches(source, Regex.Escape("_deviceEndpoints.Record")));
    }
}
