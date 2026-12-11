namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// What one Function App of the backend does. One build runs as more than one app; the
/// <c>BackendRole</c> app setting tells an app which part is its own.
/// </summary>
public enum BackendRole
{
    /// <summary>
    /// No role set: every route and all background work. The app the devices talk to, and
    /// local development.
    /// </summary>
    All = 0,

    /// <summary>
    /// The app behind the portal and the MCP server: HTTP only. It does no background work and
    /// refuses the device routes that authenticate with a TLS client certificate — nothing in
    /// front of it verifies such a handshake.
    /// </summary>
    Portal = 1,
}

/// <summary>
/// What one process of the backend runs, decided once in <c>Program.cs</c>: its role and the number
/// of queue polling workers it registered. Written to the startup metrics, which is how a deploy
/// proves that the app without background work started none.
/// </summary>
public sealed record BackendProcessShape(BackendRole Role, int QueuePollingWorkers);

/// <summary>
/// Reads <see cref="BackendRole"/> once per process and answers what a role may do. Callers that
/// decide by role take it as a value (an <c>internal</c> init property that defaults to
/// <see cref="Current"/>), so a test sets the role on its own instance and never on the process.
/// </summary>
public static class BackendRoleSetting
{
    /// <summary>The app setting that holds the role.</summary>
    public const string EnvironmentVariable = "BackendRole";

    /// <summary>The one value that selects <see cref="BackendRole.Portal"/>. Exact: no trimming, no case folding.</summary>
    public const string PortalValue = "portal";

    private static readonly Lazy<BackendRole> Lazy =
        new(() => Parse(Environment.GetEnvironmentVariable(EnvironmentVariable)));

    /// <summary>
    /// The role of this process. Throws <see cref="InvalidOperationException"/> on an unknown
    /// value: <c>Program.cs</c> reads it first, so a typo stops the app instead of quietly
    /// meaning "everything".
    /// </summary>
    public static BackendRole Current => Lazy.Value;

    internal static BackendRole Parse(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return BackendRole.All;
        if (string.Equals(raw, PortalValue, StringComparison.Ordinal))
            return BackendRole.Portal;

        // The value itself stays out of the message: app setting values never reach a log.
        throw new InvalidOperationException(
            $"{EnvironmentVariable} has an unknown value. Known: \"{PortalValue}\". " +
            "Remove the setting for the app that serves everything.");
    }

    /// <summary>
    /// Timers, queue triggers, the queue polling workers and the reconcile of the built-in rule
    /// catalogues with their tables run in exactly one app. Run twice, timers without a lease
    /// would send mail twice, and two builds would keep rewriting each other's catalogue.
    /// </summary>
    public static bool DoesBackgroundWork(this BackendRole role) => role == BackendRole.All;

    /// <summary>
    /// Whether the device routes that authenticate with a TLS client certificate are served.
    /// The platform verifies the handshake only in front of the app without a role.
    /// </summary>
    public static bool ServesCertificateRoutes(this BackendRole role) => role == BackendRole.All;

    /// <summary>Stable lower-case name for telemetry dimensions and signal rows.</summary>
    public static string Name(this BackendRole role) => role == BackendRole.Portal ? PortalValue : "all";

    /// <summary>
    /// Body text of the 421 an app answers on a route it does not serve
    /// (<see cref="ServesCertificateRoutes"/>). One text for both places that refuse.
    /// </summary>
    public const string DeviceRouteRefusedMessage = "This host does not serve device routes.";
}
