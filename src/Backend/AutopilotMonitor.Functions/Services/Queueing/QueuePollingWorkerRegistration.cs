using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Backup.Queue;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.Offboarding;
using Microsoft.Extensions.DependencyInjection;

namespace AutopilotMonitor.Functions.Services.Queueing;

/// <summary>
/// Registers the self-managed queue workers (<see cref="QueuePollingWorkerBase"/>) in one place,
/// by role. Each of them polls its queue in every process that runs it, and the platform does
/// not know about them: an app that does no background work (<see cref="BackendRole.Portal"/>)
/// registers none, or its always-running instance would take a share of every cascade. The
/// producers that put messages on these queues stay registered in every role.
/// </summary>
public static class QueuePollingWorkerRegistration
{
    /// <summary>Registers the workers the role runs and returns how many that is.</summary>
    public static int AddQueuePollingWorkers(this IServiceCollection services, BackendRole role)
    {
        if (!role.DoesBackgroundWork())
            return 0;

        var before = services.Count;
        // Session cascade delete: drains the queue DeleteSessionFunction and the retention fanout fill.
        services.AddHostedService<SessionDeletionWorker>();
        // Manual trigger of the deletion maintenance run (the timer runs the same body).
        services.AddHostedService<SessionDeletionMaintenanceQueueWorker>();
        // Tenant offboarding cascade, one envelope per tenant.
        services.AddHostedService<TenantOffboardingWorker>();
        // Manually started critical-table backups; the lease and state machine are per message.
        services.AddHostedService<CriticalTableBackupQueueWorker>();
        return services.Count - before;
    }
}
