using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>A <see cref="TelemetryClient"/> that sends nothing, for handlers that take one.</summary>
internal static class TelemetryDoubles
{
    public static TelemetryClient None() => new(new TelemetryConfiguration { DisableTelemetry = true });
}
