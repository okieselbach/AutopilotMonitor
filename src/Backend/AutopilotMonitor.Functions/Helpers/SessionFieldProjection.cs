using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// The <c>fields=</c> projection of the session search routes (search/sessions, sessions-by-event,
/// sessions-by-cve): a comma-separated keep-list of SessionSummary keys, case-insensitive. The MCP
/// tool find_sessions names these keys in the description of its fields argument; a test of the
/// MCP server compares the two lists.
/// </summary>
public static class SessionFieldProjection
{
    public static HashSet<string> ParseKeys(string fieldsParam) => new(
        fieldsParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Every session projected to <paramref name="fieldsParam"/> (see <see cref="ProjectRow"/>).</summary>
    public static List<Dictionary<string, object?>> Project(IReadOnlyList<SessionSummary> sessions, string fieldsParam)
    {
        var fields = ParseKeys(fieldsParam);
        var projected = new List<Dictionary<string, object?>>(sessions.Count);
        foreach (var s in sessions) projected.Add(ProjectRow(s, fields));
        return projected;
    }

    /// <summary>
    /// One session projected to <paramref name="fields"/>; <paramref name="addRouteKeys"/> adds the
    /// keys a route has beyond SessionSummary (sessions-by-cve: cve). If no field name matched,
    /// the row falls back to a lean default so callers passing typos still get useful data
    /// instead of empty objects.
    /// </summary>
    public static Dictionary<string, object?> ProjectRow(
        SessionSummary s, IReadOnlySet<string> fields, Action<Dictionary<string, object?>>? addRouteKeys = null)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (fields.Contains("sessionId")) dict["sessionId"] = s.SessionId;
        if (fields.Contains("tenantId")) dict["tenantId"] = s.TenantId;
        if (fields.Contains("status")) dict["status"] = s.Status.ToString();
        if (fields.Contains("serialNumber")) dict["serialNumber"] = s.SerialNumber;
        if (fields.Contains("manufacturer")) dict["manufacturer"] = s.Manufacturer;
        if (fields.Contains("model")) dict["model"] = s.Model;
        if (fields.Contains("deviceName")) dict["deviceName"] = s.DeviceName;
        if (fields.Contains("osBuild")) dict["osBuild"] = s.OsBuild;
        if (fields.Contains("osName")) dict["osName"] = s.OsName;
        if (fields.Contains("startedAt")) dict["startedAt"] = s.StartedAt;
        if (fields.Contains("completedAt")) dict["completedAt"] = s.CompletedAt;
        if (fields.Contains("durationSeconds")) dict["durationSeconds"] = s.DurationSeconds;
        if (fields.Contains("currentPhase")) dict["currentPhase"] = s.CurrentPhase;
        if (fields.Contains("failureReason")) dict["failureReason"] = s.FailureReason;
        if (fields.Contains("eventCount")) dict["eventCount"] = s.EventCount;
        if (fields.Contains("enrollmentType")) dict["enrollmentType"] = s.EnrollmentType;
        if (fields.Contains("isPreProvisioned")) dict["isPreProvisioned"] = s.IsPreProvisioned;
        if (fields.Contains("isUserDriven")) dict["isUserDriven"] = s.IsUserDriven;
        if (fields.Contains("isHybridJoin")) dict["isHybridJoin"] = s.IsHybridJoin;
        if (fields.Contains("isSelfDeployingProfile")) dict["isSelfDeployingProfile"] = s.IsSelfDeployingProfile;
        if (fields.Contains("isCloudPc")) dict["isCloudPc"] = s.IsCloudPc;
        if (fields.Contains("agentVersion")) dict["agentVersion"] = s.AgentVersion;
        if (fields.Contains("imeAgentVersion")) dict["imeAgentVersion"] = s.ImeAgentVersion;
        if (fields.Contains("geoCountry")) dict["geoCountry"] = s.GeoCountry;
        if (fields.Contains("geoAsn")) dict["geoAsn"] = s.GeoAsn;
        if (fields.Contains("geoAsOrg")) dict["geoAsOrg"] = s.GeoAsOrg;
        if (fields.Contains("rebootCount")) dict["rebootCount"] = s.RebootCount;
        if (fields.Contains("avgApiLatencyMs")) dict["avgApiLatencyMs"] = s.AvgApiLatencyMs;
        if (fields.Contains("apiRequestCount")) dict["apiRequestCount"] = s.ApiRequestCount;
        if (fields.Contains("connectionType")) dict["connectionType"] = s.ConnectionType;
        if (fields.Contains("deviceEndpoint")) dict["deviceEndpoint"] = s.DeviceEndpoint;
        if (fields.Contains("endpointFallbackReason")) dict["endpointFallbackReason"] = s.EndpointFallbackReason;
        if (fields.Contains("autopilotGroupTag")) dict["autopilotGroupTag"] = s.AutopilotGroupTag;
        if (fields.Contains("autopilotPurchaseOrderId")) dict["autopilotPurchaseOrderId"] = s.AutopilotPurchaseOrderId;
        if (fields.Contains("autopilotDisplayName")) dict["autopilotDisplayName"] = s.AutopilotDisplayName;
        if (fields.Contains("autopilotDeviceId")) dict["autopilotDeviceId"] = s.AutopilotDeviceId;
        if (fields.Contains("autopilotUserAssigned")) dict["autopilotUserAssigned"] = s.AutopilotUserAssigned;
        addRouteKeys?.Invoke(dict);

        if (dict.Count == 0)
        {
            // No field name matched — fall back to a lean default set.
            dict["sessionId"] = s.SessionId;
            dict["tenantId"] = s.TenantId;
            dict["status"] = s.Status.ToString();
            dict["startedAt"] = s.StartedAt;
        }
        return dict;
    }
}
