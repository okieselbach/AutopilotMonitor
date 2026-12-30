using AutopilotMonitor.Functions.Security;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Every read a platform role (Global Admin, Global Reader) reaches across tenants is classified for the
/// detection-improvement opt-out (DPA purpose 4). A new platform route fails here until somebody decides
/// whether it must leave opted-out tenants out (and adds the filter plus a DetectionOptOutTests case) or
/// why it may not. The classes:
/// <list type="bullet">
/// <item><b>Filtered</b> — individual sessions, events or devices of many tenants; DetectionOptOutService applies.</item>
/// <item><b>Aggregate</b> — counts and rates only (DPA purpose 3); opted-out tenants still count.</item>
/// <item><b>Targeted</b> — one named tenant or one session by id: the support path (DPA purpose 2).</item>
/// <item><b>Operational</b> — security, operation and support records (ops events, audit, distress,
/// blocked devices, customer-submitted reports, deletions, backups).</item>
/// <item><b>NoSessionData</b> — configuration, identities, rules, catalogs, platform settings.</item>
/// </list>
/// </summary>
public class DetectionOptOutRouteCoverageTests
{
    private const string Filtered = "Filtered";
    private const string Aggregate = "Aggregate";
    private const string Targeted = "Targeted";
    private const string Operational = "Operational";
    private const string NoSessionData = "NoSessionData";

    /// <summary>Platform-policy routes that read with POST.</summary>
    private static readonly HashSet<string> ReadsByPost = new(StringComparer.Ordinal)
    {
        "POST global/raw/logs",
        "POST global/session-reports/download-ticket",
        "POST global/sessions/{sessionId}/copy",
        "POST global/sessions/{sessionId}/export-ticket",
    };

    /// <summary>
    /// MemberRead routes a platform role reaches across tenants. The catalog cannot tell these from
    /// tenant-only member reads, so they are listed by hand and pinned to exist.
    /// </summary>
    private static readonly Dictionary<string, string> MemberReadWithPlatformReach = new(StringComparer.Ordinal)
    {
        ["GET search/quick"] = Filtered,
        ["GET metrics/ime-versions"] = Filtered,
        ["GET sessions/{sessionId}"] = Targeted,
        ["GET sessions/{sessionId}/events"] = Targeted,
        ["GET sessions/{sessionId}/analysis"] = Targeted,
        ["GET sessions/{sessionId}/diagnosis"] = Targeted,
        ["GET sessions/{sessionId}/annotations"] = Targeted,
        ["GET sessions/{sessionId}/time-attribution"] = Targeted,
        ["GET sessions/{sessionId}/vulnerability-report"] = Targeted,
    };

    private static readonly Dictionary<string, string> PlatformReads = new(StringComparer.Ordinal)
    {
        // Filtered
        ["GET global/sessions"] = Filtered,
        ["GET global/search/sessions"] = Filtered,
        ["GET global/raw/sessions"] = Filtered,
        ["GET global/raw/events"] = Filtered,
        ["GET global/search/sessions-by-event"] = Filtered,
        ["GET global/search/sessions-by-cve"] = Filtered,
        ["GET global/apps/sessions"] = Filtered,
        ["GET global/metrics/geographic/sessions"] = Filtered,
        ["GET global/session-annotations"] = Filtered,
        ["GET global/metrics/platform"] = Filtered,
        ["GET global/metrics/agent-efficiency"] = Filtered,
        ["GET global/raw/tables/{tableName}"] = Filtered,
        ["GET vulnerability/unmatched-software"] = Filtered,

        // Aggregate
        ["GET metrics/ime-pattern-health"] = Aggregate,
        ["GET global/metrics/summary"] = Aggregate,
        ["GET global/stats/sessions"] = Aggregate,
        ["GET global/metrics/app"] = Aggregate,
        ["GET global/metrics/fleet-health"] = Aggregate,
        ["GET global/metrics/time-attribution"] = Aggregate,
        ["GET global/metrics/device-journeys"] = Aggregate,
        ["GET global/metrics/verdict-calibration"] = Aggregate,
        ["GET global/metrics/growth"] = Aggregate,
        ["GET global/metrics/tenant-activity"] = Aggregate,
        ["GET global/apps/list"] = Aggregate,
        ["GET global/apps/analytics"] = Aggregate,
        ["GET global/metrics/geographic"] = Aggregate,
        ["GET global/metrics/usage"] = Aggregate,
        ["GET global/metrics/rule-stats"] = Aggregate,
        ["GET global/metrics/vulnerability"] = Aggregate,
        ["GET global/metrics/mcp-usage/organization"] = Aggregate,
        ["GET global/metrics/mcp-usage/overview"] = Aggregate,

        // Targeted (one tenant or one session)
        ["GET global/sessions/{sessionId}/delete/preview"] = Targeted,
        ["GET global/sessions/{sessionId}/deletion-manifest"] = Targeted,
        ["GET global/tenants/{tenantId}/deletion-manifests"] = Targeted,
        ["GET global/tenants/{tenantId}/offboarding"] = Targeted,
        ["GET global/tenants/{tenantId}/domains"] = Targeted,
        ["GET global/metrics/sla"] = Targeted,
        ["GET vulnerability/software-inventory"] = Targeted,
        ["GET config/{tenantId}/backups"] = Targeted,
        ["GET config/{tenantId}/effective-agent-config"] = Targeted,
        ["GET preview/notification-email/{tenantId}"] = Targeted,
        ["GET global/delegated-slots/{tenantId}"] = Targeted,
        ["GET global/customs-archive/{tenantId}/{historyRowKey}"] = Targeted,
        ["GET global/customs-archive/{tenantId}/{historyRowKey}/{archiveRowKey}"] = Targeted,
        // The dry run reports one session; unlike the support reads it refuses an opted-out source tenant (422).
        ["POST global/sessions/{sessionId}/copy"] = Targeted,
        // One session of the caller's own tenant; a session of another tenant is never read (it is copied first).
        ["POST global/sessions/{sessionId}/export-ticket"] = Targeted,

        // Operational
        ["GET global/session-deletions"] = Operational,
        ["GET global/tenants-with-deletion-manifests"] = Operational,
        ["GET global/audit/logs"] = Operational,
        ["GET global/presence"] = Operational,
        ["GET global/distress-reports"] = Operational,
        ["GET global/session-reports"] = Operational,
        ["POST global/session-reports/download-ticket"] = Operational,
        ["GET global/session-reports/download-url"] = Operational,
        ["GET global/devices/blocked"] = Operational,
        ["GET devices/blocked"] = Operational,
        ["GET versions/blocked"] = Operational,
        ["GET global/ops-events"] = Operational,
        ["GET maintenance/tasks"] = Operational,
        ["GET global/notifications"] = Operational,
        ["GET feedback/all"] = Operational,
        ["GET global/backups"] = Operational,
        ["GET global/backups/{backupId}"] = Operational,
        ["GET global/backups/jobs/{jobId}"] = Operational,
        ["GET global/raw/access-probe"] = Operational,
        ["GET global/metrics/tenant-device-endpoints"] = Operational,
        ["GET global/metrics/offboarded-tenants"] = Operational,
        ["POST global/raw/logs"] = Operational,

        // NoSessionData
        ["GET global/raw/tables"] = NoSessionData,
        ["GET global/config"] = NoSessionData,
        ["GET global/config/ops-channel-health"] = NoSessionData,
        ["GET config/all"] = NoSessionData,
        ["GET config/fields-schema"] = NoSessionData,
        ["GET auth/global-admins"] = NoSessionData,
        ["GET preview/whitelist"] = NoSessionData,
        ["GET preview/notification-emails"] = NoSessionData,
        ["GET global/rule-submissions"] = NoSessionData,
        ["GET global/rule-submissions/{submissionId}"] = NoSessionData,
        ["GET global/rules/gather"] = NoSessionData,
        ["GET global/rules/analyze"] = NoSessionData,
        ["GET global/email-templates/{kind}"] = NoSessionData,
        ["GET global/customs-archive"] = NoSessionData,
        ["GET vulnerability/sync-status"] = NoSessionData,
        ["GET vulnerability/cpe-mappings"] = NoSessionData,
        ["GET vulnerability/ignored-software"] = NoSessionData,
        ["GET global/mcp-users"] = NoSessionData,
        ["GET global/delegated-admins"] = NoSessionData,
        ["GET global/tenant-groups"] = NoSessionData,
        ["GET global/identity-bindings"] = NoSessionData,
        ["GET global/config/plan-tiers"] = NoSessionData,
        ["GET global/push/pairings/{pairingId}"] = NoSessionData,
        ["GET global/push/devices"] = NoSessionData,
    };

    private static string Key(EndpointPolicyEntry e) => $"{e.HttpMethod} {e.RouteTemplate}";

    [Fact]
    public void EveryPlatformRead_IsClassified()
    {
        var platformReads = EndpointAccessPolicyCatalog.Entries
            .Where(e => e.Policy is EndpointPolicy.GlobalReadOrAdmin or EndpointPolicy.GlobalReadOrDelegatedSubset or EndpointPolicy.GlobalAdminOnly)
            .Where(e => e.HttpMethod == "GET" || ReadsByPost.Contains(Key(e)))
            .Select(Key)
            .ToList();

        var unclassified = platformReads.Where(k => !PlatformReads.ContainsKey(k)).ToList();

        Assert.True(unclassified.Count == 0,
            "Classify these platform reads for the detection-improvement opt-out (and filter them if they return " +
            "sessions of many tenants): " + string.Join(", ", unclassified));
    }

    [Fact]
    public void Classification_NamesOnlyRoutesTheCatalogStillHas()
    {
        var catalog = EndpointAccessPolicyCatalog.Entries.Select(Key).ToHashSet(StringComparer.Ordinal);

        var stale = PlatformReads.Keys.Concat(MemberReadWithPlatformReach.Keys).Where(k => !catalog.Contains(k)).ToList();

        Assert.True(stale.Count == 0, "No longer in the policy catalog: " + string.Join(", ", stale));
    }

    [Fact]
    public void MemberReadWithPlatformReach_IsStillMemberRead()
    {
        var policies = EndpointAccessPolicyCatalog.Entries.ToDictionary(Key, e => e.Policy, StringComparer.Ordinal);

        Assert.All(MemberReadWithPlatformReach.Keys, k => Assert.Equal(EndpointPolicy.MemberRead, policies[k]));
    }
}
