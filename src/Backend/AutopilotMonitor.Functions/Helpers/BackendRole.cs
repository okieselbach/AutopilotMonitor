namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// What one Function App of the backend does. One build runs as more than one app; the
/// <c>BackendRole</c> app setting tells an app which part is its own.
/// </summary>
public enum BackendRole
{
    /// <summary>
    /// No role set, the background jobs app: the timers, the queue triggers, the reconcile of the
    /// built-in rule catalogues and still every route. The app that owns the settings and whose address every shipped agent has
    /// built in. It runs next to the app for devices, which runs the queue polling workers.
    /// </summary>
    All = 0,

    /// <summary>
    /// The app behind the portal and the MCP server: HTTP only. It does no background work and
    /// refuses the device routes that authenticate with a TLS client certificate — nothing in
    /// front of it verifies such a handshake.
    /// </summary>
    Portal = 1,

    /// <summary>
    /// The app the devices report to: only the routes a TLS client certificate authenticates, plus
    /// the health probe. Its platform asks for a client certificate on every request, so it can
    /// serve no caller without one, and it never takes a bootstrap token in place of the
    /// certificate. It runs the queue polling workers.
    /// </summary>
    Device = 2,

    /// <summary>
    /// The whole backend as one app: every route and all background work, the queue polling
    /// workers included. Local development. Never set at an app that runs next to another one:
    /// both would do the same background work.
    /// </summary>
    Standalone = 3,
}

/// <summary>
/// What one process of the backend runs, decided once in <c>Program.cs</c>: its role and the number
/// of queue polling workers it registered. Written to the startup metrics, which is how a deploy
/// proves which app runs them.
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

    /// <summary>The one value that selects <see cref="BackendRole.Device"/>. Exact: no trimming, no case folding.</summary>
    public const string DeviceValue = "device";

    /// <summary>The one value that selects <see cref="BackendRole.Standalone"/>. Exact: no trimming, no case folding.</summary>
    public const string StandaloneValue = "standalone";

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
        if (string.Equals(raw, DeviceValue, StringComparison.Ordinal))
            return BackendRole.Device;
        if (string.Equals(raw, StandaloneValue, StringComparison.Ordinal))
            return BackendRole.Standalone;

        // The value itself stays out of the message: app setting values never reach a log.
        throw new InvalidOperationException(
            $"{EnvironmentVariable} has an unknown value. Known: \"{PortalValue}\", \"{DeviceValue}\", \"{StandaloneValue}\". " +
            "Remove the setting for the app that owns the settings.");
    }

    /// <summary>
    /// Every answer a role gives, in one row per role. A new capability is a new member, so the
    /// compiler asks for its answer in every row; a new role without a row throws on first use,
    /// which the role tests reach for every enum value.
    /// </summary>
    private readonly record struct Capabilities(
        string Name,
        bool BackgroundWork,
        bool QueuePollingWorkers,
        bool DeviceApiProbe,
        bool CertificateRoutes,
        bool RoutesWithoutCertificate,
        bool BootstrapToken);

    private static Capabilities Of(BackendRole role) => role switch
    {
        BackendRole.All => new(
            Name: "all",
            BackgroundWork: true,
            QueuePollingWorkers: false,
            DeviceApiProbe: true,
            CertificateRoutes: true,
            RoutesWithoutCertificate: true,
            BootstrapToken: true),
        BackendRole.Portal => new(
            Name: PortalValue,
            BackgroundWork: false,
            QueuePollingWorkers: false,
            DeviceApiProbe: false,
            CertificateRoutes: false,
            RoutesWithoutCertificate: true,
            BootstrapToken: true),
        BackendRole.Device => new(
            Name: DeviceValue,
            BackgroundWork: false,
            QueuePollingWorkers: true,
            DeviceApiProbe: false,
            CertificateRoutes: true,
            RoutesWithoutCertificate: false,
            BootstrapToken: false),
        BackendRole.Standalone => new(
            Name: StandaloneValue,
            BackgroundWork: true,
            QueuePollingWorkers: true,
            DeviceApiProbe: false,
            CertificateRoutes: true,
            RoutesWithoutCertificate: true,
            BootstrapToken: true),
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };

    /// <summary>
    /// Timers, queue triggers and the reconcile of the built-in rule catalogues run in exactly one
    /// app of a deployment. Run twice, timers without a lease would send mail twice, and two
    /// builds would keep rewriting each other's catalogue.
    /// </summary>
    public static bool DoesBackgroundWork(this BackendRole role) => Of(role).BackgroundWork;

    /// <summary>
    /// Whether this app starts the queue polling workers. Exactly one app of a deployment does: a
    /// worker deletes a message its build cannot read, so two apps on different builds would lose
    /// work. It is not the app that runs the timers: next to an app for devices, that one runs them.
    /// </summary>
    public static bool RunsQueuePollingWorkers(this BackendRole role) => Of(role).QueuePollingWorkers;

    /// <summary>
    /// Whether this app asks the app for devices for its health on a timer
    /// (<c>DeviceApiAvailabilityTimer</c>). Only the app that runs the timers next to an app for
    /// devices does; a deployment that is one app has no other app to ask.
    /// </summary>
    public static bool ProbesDeviceApi(this BackendRole role) => Of(role).DeviceApiProbe;

    /// <summary>
    /// Whether the device routes that authenticate with a TLS client certificate are served.
    /// Only an app whose platform verifies that handshake serves them.
    /// </summary>
    public static bool ServesCertificateRoutes(this BackendRole role) => Of(role).CertificateRoutes;

    /// <summary>
    /// Whether routes that do not authenticate with a TLS client certificate are served: the
    /// portal and MCP routes, the bootstrap routes and the agent's distress channel. The health
    /// probe is the one such route every app answers.
    /// </summary>
    public static bool ServesRoutesWithoutCertificate(this BackendRole role) => Of(role).RoutesWithoutCertificate;

    /// <summary>
    /// Whether a bootstrap token on a request is looked at. Where it is not, the token changes
    /// nothing and the client certificate is validated like on any other request.
    /// </summary>
    public static bool EvaluatesBootstrapToken(this BackendRole role) => Of(role).BootstrapToken;

    /// <summary>Stable lower-case name for telemetry dimensions and signal rows.</summary>
    public static string Name(this BackendRole role) => Of(role).Name;

    /// <summary>
    /// Body text of the 421 an app answers on a device route it does not serve
    /// (<see cref="ServesCertificateRoutes"/>). One text for both places that refuse.
    /// </summary>
    public const string DeviceRouteRefusedMessage = "This host does not serve device routes.";

    /// <summary>
    /// Body text of the 421 the app for devices answers on every other route
    /// (<see cref="ServesRoutesWithoutCertificate"/>). One text for both places that refuse.
    /// </summary>
    public const string NonDeviceRouteRefusedMessage = "This host serves device routes only.";
}
