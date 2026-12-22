using System.Collections.Specialized;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Server-side "exclude deletions" audit view. Per-session deletion bookkeeping
/// (deletion_started/deletion_completed) is written with the triggering
/// operator's UPN — not System.Maintenance — so a cleanup sweep floods the
/// audit table with rows the performer exclusion does not catch. The "All
/// (excl. deletions)" view must drop these in the OData query so a page is
/// back-filled with real entries instead of coming back empty.
/// </summary>
public class AuditLogDeletionExclusionTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Tenant_filter_includes_deletion_exclusion_only_when_requested()
    {
        var without = TableStorageService.BuildAuditLogFilter(Tenant.ToString(), null, null, excludeDeletions: false);
        var with = TableStorageService.BuildAuditLogFilter(Tenant.ToString(), null, null, excludeDeletions: true);

        Assert.DoesNotContain("deletion_started", without);
        Assert.DoesNotContain("deletion_completed", without);

        Assert.Contains("Action ne 'deletion_started'", with);
        Assert.Contains("Action ne 'deletion_completed'", with);
    }

    [Fact]
    public void Global_fanout_filter_includes_deletion_exclusion_only_when_requested()
    {
        var without = TableStorageService.BuildAuditLogFilterWithRowKeyBound(
            Tenant.ToString(), null, null, rowKeyBound: null, excludeDeletions: false);
        var with = TableStorageService.BuildAuditLogFilterWithRowKeyBound(
            Tenant.ToString(), null, null, rowKeyBound: null, excludeDeletions: true);

        Assert.DoesNotContain("deletion_started", without);
        Assert.Contains("Action ne 'deletion_started'", with);
        Assert.Contains("Action ne 'deletion_completed'", with);
    }

    [Fact]
    public void Exclusion_clause_is_identical_across_tenant_and_global_paths()
    {
        // Both code paths must drop the same actions; a drift would let deletion
        // noise leak back into one of the two views.
        var tenant = TableStorageService.BuildAuditLogFilter(Tenant.ToString(), null, null, excludeDeletions: true);
        var global = TableStorageService.BuildAuditLogFilterWithRowKeyBound(
            Tenant.ToString(), null, null, rowKeyBound: null, excludeDeletions: true);

        var clause = TableStorageService.DeletionExclusionClause();
        Assert.Contains(clause, tenant);
        Assert.Contains(clause, global);
    }

    [Fact]
    public void Exclusion_does_not_disturb_the_performer_suppression()
    {
        // The pre-existing System.Maintenance suppression must survive alongside
        // the new clause — both noise sources stay filtered.
        // Its one exception, the device block of the event limit, stays inside the brackets.
        var with = TableStorageService.BuildAuditLogFilter(Tenant.ToString(), null, null, excludeDeletions: true);
        var global = TableStorageService.BuildAuditLogFilterWithRowKeyBound(
            Tenant.ToString(), null, null, rowKeyBound: null, excludeDeletions: true);
        const string clause = "(PerformedBy ne 'System.Maintenance' or EntityType eq 'DeviceBlock') and ";
        Assert.StartsWith(clause, with);
        Assert.Contains(" and " + clause, global);
    }

    // ── Only what the retention deleted on its own ──────────────────────────────

    private const string RetentionClause = "(Action ne 'deletion_completed' or PerformedBy ne 'system (maintenance)')";

    [Fact]
    public void Retention_exclusion_is_the_same_clause_on_both_paths_and_only_when_requested()
    {
        var filters = new AuditLogQueryFilters { ExcludeRetentionDeletions = true };
        var tenant = TableStorageService.BuildAuditLogFilter(Tenant.ToString(), null, null, excludeDeletions: false, filters);
        var global = TableStorageService.BuildAuditLogFilterWithRowKeyBound(
            Tenant.ToString(), null, null, rowKeyBound: null, excludeDeletions: false, filters);

        // One parenthesised clause: without the brackets the "or" would undo every other clause of the filter.
        Assert.Contains(" and " + RetentionClause, tenant);
        Assert.Contains(" and " + RetentionClause, global);
        // A deletion an admin started is an admin action: its rows are not excluded by action alone.
        Assert.DoesNotContain("deletion_started", tenant);

        var without = TableStorageService.BuildAuditLogFilter(
            Tenant.ToString(), null, null, excludeDeletions: false, new AuditLogQueryFilters { Action = "config_updated" });
        Assert.DoesNotContain("system (maintenance)", without);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("", false)]
    public void Retention_exclusion_travels_from_the_query_into_the_next_link(string value, bool excluded)
    {
        var parsed = AuditLogFilterRequest.Parse(new NameValueCollection { { "excludeRetentionDeletions", value } });
        Assert.Equal(excluded, parsed.ExcludeRetentionDeletions);
        Assert.Equal(!excluded, parsed.IsEmpty);

        // The extras are bound into the continuation fingerprint and echoed on nextLink: a follow-up page
        // that lost the flag would list the deletions again.
        var extras = AuditLogFilterRequest.ToExtras(parsed);
        Assert.Equal(excluded, extras.Contains(new KeyValuePair<string, string?>("excludeRetentionDeletions", "true")));
    }
}
