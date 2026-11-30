using AutopilotMonitor.Functions.Services;

namespace AutopilotMonitor.Functions.Tests;

/// <summary><see cref="DetectionOptOutService"/> instances over a fixed opt-out set, for handler tests.</summary>
internal static class OptOutDoubles
{
    public static DetectionOptOutService None() => Of();

    public static DetectionOptOutService Of(params string[] optedOutTenantIds)
    {
        IReadOnlySet<string> set = new HashSet<string>(optedOutTenantIds, StringComparer.OrdinalIgnoreCase);
        return new DetectionOptOutService(() => Task.FromResult(set));
    }
}
