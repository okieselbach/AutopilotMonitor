using System.Collections.Generic;
using System.Collections.Specialized;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Pagination;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// PR 5 (mcp-pagination-rollout) — pagination wiring on
/// <c>GET /api/search/sessions</c> + <c>GET /api/global/search/sessions</c>.
/// Replaces the legacy <c>?limit=</c> wire shape with the rollout plan's
/// <c>?pageSize=</c> + <c>?continuation=</c> + <c>nextLink</c> contract.
/// </summary>
public class SearchSessionsPaginationTests
{
    private const string TenantA = "a1b2c3d4-e5f6-7890-abcd-ef1234567890";
    private const string TenantB = "b2c3d4e5-f6a7-8901-bcde-f12345678901";

    private static SessionSearchFilter SimpleFilter() => new() { Status = "Failed", Manufacturer = "Microsoft" };

    private static SessionSearchFilter HardwareFilter() => new()
    {
        Status = "Failed",
        DeviceProperties = new Dictionary<string, string>
        {
            ["tpm_status.specVersion"] = "2.0",
            ["hardware_spec.ramTotalGB"] = ">=8",
        },
    };

    // ────────── ParsePagination ─────────────────────────────────────────────

    [Fact]
    public void ParsePagination_with_no_params_returns_default_pageSize()
    {
        var parsed = SearchSessionsPagination.ParsePagination(new NameValueCollection());

        Assert.Null(parsed.Error);
        Assert.Equal(SearchSessionsPagination.DefaultPageSize, parsed.PageSize);
        Assert.Null(parsed.Continuation);
    }

    [Fact]
    public void ParsePagination_honours_pageSize_and_continuation()
    {
        var parsed = SearchSessionsPagination.ParsePagination(new NameValueCollection
        {
            { "pageSize", "200" },
            { "continuation", "ENCODED" },
        });

        Assert.Equal(200, parsed.PageSize);
        Assert.Equal("ENCODED", parsed.Continuation);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1001")]
    [InlineData("banana")]
    public void ParsePagination_rejects_invalid_pageSize(string raw)
    {
        var parsed = SearchSessionsPagination.ParsePagination(
            new NameValueCollection { { "pageSize", raw } });
        Assert.NotNull(parsed.Error);
    }

    // ────────── Token round-trip + cross-binding rejections ─────────────────

    private static readonly string ScanToken = new ScanCursor("store-token", "pk", "rk", RowsBefore: 3).Encode();

    [Fact]
    public void TryAcceptContinuation_round_trips_for_matching_filter()
    {
        var filter = SimpleFilter();
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, filterTenantId: null, filter);
        var encoded = ContinuationToken.Encode(ScanToken, TenantA, fp);

        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, filterTenantId: null, filter,
            mergesTenants: false, out var inner, out var reason);

        Assert.True(ok);
        Assert.Null(reason);
        Assert.Equal(ScanToken, inner);
    }

    /// <summary>
    /// A signed cursor of the former pagination carries a bare store token. On either search path (the
    /// index scan and the device-property path both fill their pages) it would resume at a store page
    /// instead of behind the last delivered row, so it is refused by name and the caller starts again
    /// at the first page.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryAcceptContinuation_refuses_a_store_token_as_legacy(bool deviceProperties)
    {
        var filter = deviceProperties
            ? new SessionSearchFilter { DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" } }
            : SimpleFilter();
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, filterTenantId: null, filter);
        var encoded = ContinuationToken.Encode("rawAzure", TenantA, fp);

        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, filterTenantId: null, filter,
            mergesTenants: false, out var inner, out var reason);

        Assert.False(ok);
        Assert.Equal("legacy_cursor", reason);
        Assert.Equal(string.Empty, inner);
    }

    [Fact]
    public void TryAcceptContinuation_keeps_the_scan_cursor_of_the_device_property_path()
    {
        var filter = new SessionSearchFilter { DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" } };
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, filterTenantId: null, filter);
        var encoded = ContinuationToken.Encode(ScanToken, TenantA, fp);

        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, filterTenantId: null, filter,
            mergesTenants: false, out var inner, out var reason);

        Assert.True(ok);
        Assert.Null(reason);
        Assert.Equal(ScanToken, inner);
    }

    [Fact]
    public void TryAcceptContinuation_rejects_token_for_different_caller()
    {
        var filter = SimpleFilter();
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, filterTenantId: null, filter);
        var encoded = ContinuationToken.Encode(ScanToken, TenantA, fp);

        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantB, filterTenantId: null, filter,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("cross_tenant", reason);
    }

    private static IEnumerable<string> WritableFilterProperties()
        => typeof(SessionSearchFilter).GetProperties().Where(p => p.CanWrite).Select(p => p.Name);

    public static TheoryData<string> FilterProperties()
    {
        var names = new TheoryData<string>();
        foreach (var property in WritableFilterProperties())
            names.Add(property);
        return names;
    }

    /// <summary>A filter with exactly this property set; every property of one type gets the same value.</summary>
    private static SessionSearchFilter FilterWithOnly(string property)
    {
        var info = typeof(SessionSearchFilter).GetProperty(property)!;
        var type = Nullable.GetUnderlyingType(info.PropertyType) ?? info.PropertyType;
        object sample =
            type == typeof(string) ? "sample"
            : type == typeof(bool) ? true
            : type == typeof(int) ? 3
            : type == typeof(DateTime) ? new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
            : type == typeof(Dictionary<string, string>) ? new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" }
            : throw new InvalidOperationException($"No sample value for {info.PropertyType}: extend this test.");
        var filter = new SessionSearchFilter();
        info.SetValue(filter, sample);
        return filter;
    }

    private static string FingerprintOf(SessionSearchFilter filter)
        => SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, filter);

    /// <summary>
    /// A cursor is bound to the whole filter. A filter property the fingerprint leaves out
    /// lets a cursor be replayed under another value of it.
    /// </summary>
    [Theory]
    [MemberData(nameof(FilterProperties))]
    public void Every_filter_property_changes_the_fingerprint(string property)
        => Assert.NotEqual(FingerprintOf(new SessionSearchFilter()), FingerprintOf(FilterWithOnly(property)));

    /// <summary>
    /// Two properties bound under one name would let a cursor of one filter be replayed under
    /// the other with the same value.
    /// </summary>
    [Fact]
    public void No_two_filter_properties_share_a_fingerprint()
    {
        var shared = WritableFilterProperties()
            .GroupBy(property => FingerprintOf(FilterWithOnly(property)))
            .Where(group => group.Count() > 1)
            .Select(group => string.Join(" = ", group))
            .ToList();

        Assert.Empty(shared);
    }

    [Fact]
    public void TryAcceptContinuation_rejects_token_when_status_changes()
    {
        var filterFailed = new SessionSearchFilter { Status = "Failed" };
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, filterFailed);
        var encoded = ContinuationToken.Encode("rawAzure", TenantA, fp);

        var filterSucceeded = new SessionSearchFilter { Status = "Succeeded" };
        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, null, filterSucceeded,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("filter_mismatch", reason);
    }

    [Fact]
    public void TryAcceptContinuation_rejects_token_when_agentVersionPrefix_changes()
    {
        // Prefix is fingerprint-bound — a token issued for "2.0." must not seek
        // into a "2.1." continuation under the same caller / same other filters.
        var filterV20 = new SessionSearchFilter { AgentVersionPrefix = "2.0." };
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, filterV20);
        var encoded = ContinuationToken.Encode("rawAzure", TenantA, fp);

        var filterV21 = new SessionSearchFilter { AgentVersionPrefix = "2.1." };
        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, null, filterV21,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("filter_mismatch", reason);
    }

    [Fact]
    public void TryAcceptContinuation_distinguishes_exact_match_from_prefix_match_on_agentVersion()
    {
        // AgentVersion="2.0.626" and AgentVersionPrefix="2.0.626" select different
        // result sets (the prefix would also match "2.0.6260" if such existed).
        // The fingerprint must differentiate.
        var filterExact = new SessionSearchFilter { AgentVersion = "2.0.626" };
        var fpExact = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, filterExact);
        var encodedExact = ContinuationToken.Encode("rawAzure", TenantA, fpExact);

        var filterPrefix = new SessionSearchFilter { AgentVersionPrefix = "2.0.626" };
        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encodedExact, "search:tenant", TenantA, null, filterPrefix,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("filter_mismatch", reason);
    }

    [Fact]
    public void TryAcceptContinuation_rejects_token_across_scan_and_snapshot_paths()
    {
        // Same other filters, but adding/removing deviceProperties switches the
        // backend code path (scan ↔ device-snapshot). The fingerprint encodes
        // "path" so the cursor can't be replayed across paths.
        var simple = SimpleFilter();
        var hardware = HardwareFilter();
        var fpScan = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, simple);
        var encoded = ContinuationToken.Encode("rawAzure", TenantA, fpScan);

        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, null, hardware,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("filter_mismatch", reason);
    }

    [Fact]
    public void TryAcceptContinuation_rejects_token_when_device_property_changes()
    {
        var filterTpm20 = new SessionSearchFilter
        {
            DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" },
        };
        var fp = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, filterTpm20);
        var encoded = ContinuationToken.Encode("rawAzure", TenantA, fp);

        var filterTpm12 = new SessionSearchFilter
        {
            DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "1.2" },
        };
        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:tenant", TenantA, null, filterTpm12,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("filter_mismatch", reason);
    }

    [Fact]
    public void TryAcceptContinuation_rejects_token_when_scope_changes()
    {
        var filter = SimpleFilter();
        var fpTenant = SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, filter);
        var encoded = ContinuationToken.Encode("rawAzure", TenantA, fpTenant);

        var ok = SearchSessionsPagination.TryAcceptContinuation(
            encoded, "search:global", TenantA, null, filter,
            mergesTenants: false, out _, out var reason);

        Assert.False(ok);
        Assert.Equal("filter_mismatch", reason);
    }

    // ────────── BuildNextLink ───────────────────────────────────────────────

    [Fact]
    public void BuildNextLink_echoes_filter_params_and_drops_legacy_keys()
    {
        var query = new NameValueCollection
        {
            { "status", "Failed" },
            { "manufacturer", "Microsoft" },
            { "limit", "100" },                  // legacy — must be dropped
            { "pageSize", "200" },               // owned by new contract — overwritten
            { "continuation", "STALE" },         // owned by new contract — overwritten
            { "prop.tpm_status.specVersion", "2.0" },
        };

        var link = SearchSessionsPagination.BuildNextLink(
            "/api/search/sessions", 50, "FRESH+/=", query);

        Assert.StartsWith("/api/search/sessions?", link);
        Assert.Contains("pageSize=50", link);
        Assert.Contains("continuation=FRESH%2B%2F%3D", link);
        Assert.Contains("status=Failed", link);
        Assert.Contains("manufacturer=Microsoft", link);
        Assert.Contains("prop.tpm_status.specVersion=2.0", link);
        Assert.DoesNotContain("limit=", link);
        Assert.DoesNotContain("STALE", link);
    }

    [Fact]
    public void Only_an_index_search_without_a_tenant_and_without_free_text_merges_the_tenants()
    {
        Assert.True(SearchSessionsPagination.MergesTenants(null, new SessionSearchFilter { Status = "Failed" }));
        Assert.False(SearchSessionsPagination.MergesTenants(TenantA, new SessionSearchFilter { Status = "Failed" }));
        Assert.False(SearchSessionsPagination.MergesTenants(null, new SessionSearchFilter { Q = "kiosk" }));
        Assert.False(SearchSessionsPagination.MergesTenants(
            null, new SessionSearchFilter { DeviceProperties = new Dictionary<string, string> { ["tpm_status.specVersion"] = "2.0" } }));
    }

    [Fact]
    public void A_merged_search_takes_only_a_cursor_behind_a_merge_watermark()
    {
        var watermark = PerPartitionFanOutMerge.EncodeWatermark(new PerPartitionFanOutMerge.Watermark("2516044031999999999_x", TenantA));
        var filter = new SessionSearchFilter { Status = "Failed" };
        string? RejectReason(ScanCursor cursor, bool merges)
        {
            var fp = SearchSessionsPagination.Fingerprint("search:global", TenantA, null, filter);
            SearchSessionsPagination.TryAcceptContinuation(
                ContinuationToken.Encode(cursor.Encode(), TenantA, fp), "search:global", TenantA, null, filter, merges, out _, out var reason);
            return reason;
        }

        Assert.Null(RejectReason(new ScanCursor(watermark, null, null, 0), merges: true));
        // Minted when this search still read tenant after tenant.
        Assert.Equal("legacy_cursor", RejectReason(new ScanCursor("1!76!store-token", null, null, 0), merges: true));
        Assert.Equal("legacy_cursor", RejectReason(new ScanCursor(null, "pk", "rk", 3), merges: true));
        Assert.Null(RejectReason(new ScanCursor("1!76!store-token", null, null, 0), merges: false));
    }

    [Fact]
    public void Fingerprint_is_stable_regardless_of_deviceProperties_iteration_order()
    {
        var f1 = new SessionSearchFilter
        {
            DeviceProperties = new Dictionary<string, string>
            {
                ["a"] = "1",
                ["b"] = "2",
            },
        };
        var f2 = new SessionSearchFilter
        {
            DeviceProperties = new Dictionary<string, string>
            {
                ["b"] = "2",
                ["a"] = "1",
            },
        };
        Assert.Equal(
            SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, f1),
            SearchSessionsPagination.Fingerprint("search:tenant", TenantA, null, f2));
    }
}
