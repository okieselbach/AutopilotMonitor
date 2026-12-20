using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static AutopilotMonitor.Functions.Tests.Storage.SessionFillFixture;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The annotation list fills its pages against real Table Storage semantics: the rule id and the free text, which
/// the store cannot apply, and the opted-out tenant no longer shorten a page; every page but the last is full and
/// the last is never empty. The rows come from the production writer.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionAnnotationFillStorageTests
{
    private const string Tenant = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    /// <summary>Sorts before <see cref="Tenant"/>: in a platform list its rows come first.</summary>
    private const string OptedOut = "5a5a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";

    private const string Rule = "ANALYZE-APP-001";

    private static readonly string[] Tables = { Constants.TableNames.SessionAnnotations };

    private static TableSessionAnnotationRepository Repository(AzuriteTables tables)
        => new(StorageService(tables, Tables), NullLogger<TableSessionAnnotationRepository>.Instance);

    private static SessionAnnotation Annotation(string tenantId, string sessionId, string note, params string[] ruleIds) => new()
    {
        TenantId = tenantId,
        SessionId = sessionId,
        Lane = AnnotationLanes.Operator,
        Verdict = "analysis_correct",
        Note = note,
        AuthorUpn = "operator@example.net",
        AuthorDisplayName = "Operator",
        CreatedByUpn = "operator@example.net",
        CreatedAtUtc = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc),
        UpdatedAtUtc = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc),
        RuleIds = ruleIds.ToList(),
    };

    [Theory, AzuriteStore]
    public async Task A_rule_id_fills_every_page_and_the_walk_brings_each_match_once(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var repository = Repository(tables);
        for (var i = 0; i < 20; i++)
            await repository.UpsertAsync(Annotation(Tenant, Id(i), $"note {i}", i % 4 == 0 ? new[] { Rule } : Array.Empty<string>()));

        var pages = await WalkAsync(cursor => repository.QueryPageAsync(
            Tenant, lane: null, verdict: null, ruleId: Rule, query: null, dateFrom: null, dateTo: null,
            pageSize: 2, cursor, hiddenTenantIds: []));

        Assert.Equal(new[] { 2, 2, 1 }, pages.Select(p => p.Items.Count));
        Assert.Equal(new[] { 0, 4, 8, 12, 16 }.Select(i => Id(i)), pages.SelectMany(p => p.Items).Select(a => a.SessionId));
        Assert.All(pages, p => Assert.False(p.Partial));
    }

    [Theory, AzuriteStore]
    public async Task A_free_text_call_looks_at_ten_rows_per_requested_item_and_says_when_it_stopped_early(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var repository = Repository(tables);
        // Forty annotations; the note matches on every fifteenth.
        for (var i = 0; i < 40; i++)
            await repository.UpsertAsync(Annotation(Tenant, Id(i), i % 15 == 0 ? $"kiosk {i}" : $"desk {i}"));

        var first = await repository.QueryPageAsync(
            Tenant, lane: null, verdict: null, ruleId: null, query: "KIOSK", dateFrom: null, dateTo: null,
            pageSize: 3, continuation: null, hiddenTenantIds: []);

        // Thirty rows (sessions 0 to 29) hold two of the three matches: the page says it ended early.
        Assert.Equal(new[] { Id(0), Id(15) }, first.Items.Select(a => a.SessionId));
        Assert.True(first.Partial);
        Assert.Equal("rows", first.Scan!.StopReason);
        Assert.NotNull(first.NextRawToken);

        var second = await repository.QueryPageAsync(
            Tenant, lane: null, verdict: null, ruleId: null, query: "KIOSK", dateFrom: null, dateTo: null,
            pageSize: 3, first.NextRawToken, hiddenTenantIds: []);
        Assert.Equal(new[] { Id(30) }, second.Items.Select(a => a.SessionId));
        Assert.False(second.Partial);
        Assert.Null(second.NextRawToken);
    }

    [Theory, AzuriteStore]
    public async Task The_opted_out_tenant_is_left_out_while_the_platform_list_fills(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(Tables);
        var repository = Repository(tables);
        for (var i = 0; i < 6; i++)
            await repository.UpsertAsync(Annotation(OptedOut, Id(i, '5'), "wifi drop"));
        for (var i = 0; i < 3; i++)
            await repository.UpsertAsync(Annotation(Tenant, Id(i), i == 1 ? "lan only" : "wifi drop"));

        var visible = await WalkAsync(cursor => repository.QueryPageAsync(
            tenantId: null, lane: null, verdict: null, ruleId: null, query: null, dateFrom: null, dateTo: null,
            pageSize: 2, cursor, hiddenTenantIds: [OptedOut.ToUpperInvariant()]));
        var wifi = await WalkAsync(cursor => repository.QueryPageAsync(
            tenantId: null, lane: null, verdict: null, ruleId: null, query: "WIFI", dateFrom: null, dateTo: null,
            pageSize: 1, cursor, hiddenTenantIds: [OptedOut]));
        var all = await repository.QueryPageAsync(
            tenantId: null, lane: null, verdict: null, ruleId: null, query: null, dateFrom: null, dateTo: null,
            pageSize: 50, continuation: null, hiddenTenantIds: []);

        Assert.Equal(new[] { 2, 1 }, visible.Select(p => p.Items.Count));
        Assert.All(visible.SelectMany(p => p.Items), a => Assert.Equal(Tenant, a.TenantId));
        Assert.Equal(new[] { Id(0), Id(2) }, wifi.SelectMany(p => p.Items).Select(a => a.SessionId));
        Assert.Equal(9, all.Items.Count);
        Assert.Equal(OptedOut, all.Items[0].TenantId);
    }
}
