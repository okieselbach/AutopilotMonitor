using System.Net;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Metrics;
using AutopilotMonitor.Functions.Services.Offboarding;
using AutopilotMonitor.Functions.Tests.Offboarding;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Offboarding;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutopilotMonitor.Functions.Tests;

/// <summary><c>GET global/metrics/offboarded-tenants</c>: which offboardings count and what is known about them.</summary>
public class GetOffboardedTenantsFunctionTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    private static readonly DateTime LeftAt = new(2026, 11, 3, 13, 11, 11, DateTimeKind.Utc);

    private static OffboardingHistoryEntry Entry(
        string status = "Completed", string? deleted = null, int? queued = 0, DateTime? at = null) => new()
    {
        PartitionKey = Constants.OffboardingPartitionKeys.History,
        RowKey = $"{at ?? LeftAt:yyyyMMddHHmmssfff}_{Tenant}",
        TenantId = Tenant,
        DomainName = "contoso.example",
        InitiatedBy = "admin@contoso.example",
        NotificationEmail = "ops@contoso.example",
        OffboardedAt = at ?? LeftAt,
        Status = status,
        DeletedRowCountsJson = deleted,
        CascadeSessionsEnqueued = queued,
    };

    private static OffboardedTenantItem Only(OffboardingHistoryEntry entry)
        => Assert.Single(OffboardedTenantsBuilder.Build(new[] { entry }).Offboardings);

    [Theory]
    [InlineData("Initiated")]
    [InlineData("InProgress")]
    [InlineData("Failed")]
    public void An_offboarding_that_did_not_complete_is_no_lost_tenant(string status)
        => Assert.Empty(OffboardedTenantsBuilder.Build(new[] { Entry(status) }).Offboardings);

    [Fact]
    public void Entries_come_oldest_first_and_a_second_offboarding_is_its_own_entry()
    {
        var result = OffboardedTenantsBuilder.Build(new[] { Entry(at: LeftAt.AddDays(30)), Entry() });

        Assert.Equal(new[] { LeftAt, LeftAt.AddDays(30) }, result.Offboardings.Select(o => o.OffboardedAt));
    }

    [Theory]
    // Never enrolled: the wipe found account rows only.
    [InlineData("{\"AuditLogs\":13,\"SessionTombstones\":0,\"UsageMetrics\":0,\"PlatformStats\":0}", 0, 0, false)]
    // Every session leaves a tombstone.
    [InlineData("{\"SessionTombstones\":16,\"UsageMetrics\":2,\"PlatformStats\":1}", 16, 16, true)]
    // An interrupted first pass had queued a part already: the tombstones hold them all.
    [InlineData("{\"SessionTombstones\":1105,\"PlatformStats\":1}", 798, 1105, true)]
    // The sessions had aged out more than 7 days before: no tombstone, but usage days and the counter.
    [InlineData("{\"SessionTombstones\":0,\"UsageMetrics\":1,\"PlatformStats\":0}", 0, 0, true)]
    [InlineData("{\"SessionTombstones\":0,\"UsageMetrics\":0,\"PlatformStats\":1}", 0, 0, true)]
    // The counts were never written; what was queued is known from an earlier phase.
    [InlineData(null, 4, 4, true)]
    [InlineData(null, null, 0, false)]
    public void Sessions_and_enrollment_come_from_what_the_wipe_deleted(string? deleted, int? queued, int sessions, bool enrolled)
    {
        var item = Only(Entry(deleted: deleted, queued: queued));

        Assert.Equal(sessions, item.Sessions);
        Assert.Equal(enrolled, item.Enrolled);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(FakeOffboardingAuditRepository repo)
    {
        var function = new GetOffboardedTenantsFunction(NullLogger<GetOffboardedTenantsFunction>.Instance, repo);
        var (req, _) = EndpointHarness.Request(Tenant, path: "/api/global/metrics/offboarded-tenants");

        var response = await function.Run(req);

        response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(response.Body);
        return (response.StatusCode, doc.RootElement.Clone());
    }

    [Fact]
    public async Task The_route_answers_without_the_people_of_the_tenant()
    {
        var repo = new FakeOffboardingAuditRepository();
        await repo.InsertHistoryAsync(Entry());

        var (status, body) = await CallAsync(repo);

        Assert.Equal(HttpStatusCode.OK, status);
        var item = Assert.Single(body.GetProperty("offboardings").EnumerateArray());
        Assert.Equal("contoso.example", item.GetProperty("domainName").GetString());
        // The history row also names the admin who left and the notification address.
        Assert.DoesNotContain("@", body.GetRawText());
    }

    [Fact]
    public async Task A_failed_read_is_an_error_never_an_empty_list()
    {
        // An empty list would read as "no customer ever left".
        var repo = new FakeOffboardingAuditRepository { ThrowOnHistoryQuery = new InvalidOperationException("table down") };

        var (status, body) = await CallAsync(repo);

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.False(body.TryGetProperty("offboardings", out _));
        Assert.DoesNotContain("table down", body.GetRawText());
    }
}
