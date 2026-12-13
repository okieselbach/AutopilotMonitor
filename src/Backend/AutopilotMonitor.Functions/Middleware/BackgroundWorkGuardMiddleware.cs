using AutopilotMonitor.Functions.Helpers;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Middleware;

/// <summary>
/// Second line behind the per-function switch-off entries of an app that does no background work
/// (<see cref="BackendRole.Portal"/>, <see cref="BackendRole.Device"/>): the deploy disables every timer and queue trigger there, and
/// this step catches one that runs anyway (an entry removed by hand, a function added between two
/// deploys). HTTP invocations and an app that does the background work pass untouched.
/// </summary>
public sealed class BackgroundWorkGuardMiddleware : IFunctionsWorkerMiddleware
{
    internal const string TimerTriggerBinding = "timerTrigger";

    /// <summary>What the guard does with one invocation.</summary>
    internal enum Verdict
    {
        /// <summary>Not this guard's business: HTTP, or an app that does background work.</summary>
        Run,
        /// <summary>
        /// A message-driven trigger in the wrong app: runs, and is reported. The handler is the same
        /// build and works correctly; skipping it would cost the message one of its delivery attempts.
        /// </summary>
        RunAndReport,
        /// <summary>
        /// A timer in the wrong app: skipped and reported. The same timer runs in the app that does
        /// the background work, and several timers hold no lease against a second run.
        /// </summary>
        Skip,
    }

    private readonly ILogger<BackgroundWorkGuardMiddleware> _logger;

    /// <summary>
    /// What this app serves. A property, so a test decides one instance as another app without the
    /// process-wide setting.
    /// </summary>
    internal BackendRole Role { get; init; } = BackendRoleSetting.Current;

    public BackgroundWorkGuardMiddleware(ILogger<BackgroundWorkGuardMiddleware> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Pure decision. <paramref name="triggerBindingTypes"/> are the binding types of the function's
    /// inputs (<c>httpTrigger</c>, <c>timerTrigger</c>, <c>queueTrigger</c>, ...).
    /// </summary>
    internal static Verdict Decide(BackendRole role, bool isHttp, IEnumerable<string?> triggerBindingTypes)
    {
        if (isHttp || role.DoesBackgroundWork())
            return Verdict.Run;
        return triggerBindingTypes.Any(t => string.Equals(t, TimerTriggerBinding, StringComparison.OrdinalIgnoreCase))
            ? Verdict.Skip
            : Verdict.RunAndReport;
    }

    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        var verdict = Decide(
            Role,
            isHttp: context.GetHttpContext() != null,
            context.FunctionDefinition.InputBindings.Values.Select(b => b.Type));

        if (verdict == Verdict.Run)
        {
            await next(context);
            return;
        }

        // Error level on purpose: only Warning and above leave the worker, and this means the
        // switch-off entries of this app are incomplete.
        if (verdict == Verdict.Skip)
        {
            _logger.LogError(
                "[BackgroundWorkGuard] SKIPPED {Function}: a timer ran in an app with role {Role}, which does no background work. Disable it there (AzureWebJobs.{Function}.Disabled).",
                context.FunctionDefinition.Name, Role.Name(), context.FunctionDefinition.Name);
            return;
        }

        _logger.LogError(
            "[BackgroundWorkGuard] RAN {Function}: a background trigger ran in an app with role {Role}, which does no background work. Disable it there (AzureWebJobs.{Function}.Disabled).",
            context.FunctionDefinition.Name, Role.Name(), context.FunctionDefinition.Name);
        await next(context);
    }
}
