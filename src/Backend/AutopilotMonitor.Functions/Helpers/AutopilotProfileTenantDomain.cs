using System.Text.Json;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// Reads the tenant domain of the Autopilot profile out of the stored <c>autopilot_profile</c> event data (the
/// DeviceSnapshot column <c>Props_autopilot_profile</c>). Agents since 2026-07 send the device's Autopilot
/// diagnostics key as <c>diagnosticsRegistry</c>; older records carry the domain only inside the policy cache, a JSON
/// string, either at its top or in <c>CloudAssignedAadServerData</c> (a JSON string again).
/// </summary>
internal static class AutopilotProfileTenantDomain
{
    private const string DomainField = "CloudAssignedTenantDomain";

    /// <summary>The domain as the device reported it, or null when the record carries none or cannot be read.</summary>
    internal static string? Read(string? eventDataJson)
    {
        try
        {
            if (UpstreamJson.ParseObjectOrNull(eventDataJson) is not { } data)
                return null;

            if (data.TryGetProperty("diagnosticsRegistry", out var registry) && registry.ValueKind == JsonValueKind.Object
                && NonEmpty(UpstreamJson.GetString(registry, DomainField)) is { } fromRegistry)
                return fromRegistry;

            if (UpstreamJson.ParseObjectOrNull(UpstreamJson.GetString(data, "PolicyJsonCache")) is not { } policy)
                return null;
            if (NonEmpty(UpstreamJson.GetString(policy, DomainField)) is { } fromPolicy)
                return fromPolicy;

            return UpstreamJson.ParseObjectOrNull(UpstreamJson.GetString(policy, "CloudAssignedAadServerData")) is { } server
                   && server.TryGetProperty("ZeroTouchConfig", out var zeroTouch) && zeroTouch.ValueKind == JsonValueKind.Object
                ? NonEmpty(UpstreamJson.GetString(zeroTouch, DomainField))
                : null;
        }
        catch (JsonException)
        {
            // One unreadable record must not cost the others their answer.
            return null;
        }
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
