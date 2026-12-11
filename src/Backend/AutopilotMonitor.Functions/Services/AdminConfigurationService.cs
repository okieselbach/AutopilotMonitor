using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Service for managing global admin configuration.
    /// Caching and business logic layer — delegates storage to IConfigRepository.
    /// </summary>
    public class AdminConfigurationService
    {
        private readonly IConfigRepository _configRepo;
        private readonly ILogger<AdminConfigurationService> _logger;
        private readonly IMemoryCache _cache;

        private const string CacheKey = "admin-config";
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);

        // Concurrent misses (cold start, after invalidation) share one repository read instead of
        // each issuing their own (audit 2026-09-05 F12). Lazy guarantees a single factory run.
        private readonly ConcurrentDictionary<string, Lazy<Task<AdminConfiguration>>> _inFlight = new();

        /// <summary>
        /// Where <see cref="UpdateAsync"/> tells the other processes that the row changed. A property,
        /// so a test hands its own in.
        /// </summary>
        internal ICacheSignals Signals { get; init; } = CacheSignals.Process;

        public AdminConfigurationService(IConfigRepository configRepo, ILogger<AdminConfigurationService> logger, IMemoryCache cache)
        {
            _configRepo = configRepo;
            _logger = logger;
            _cache = cache;
        }

        /// <summary>
        /// Gets global admin configuration (uses cache with 5-minute TTL).
        /// <para>
        /// Virtual so it can be mocked via Moq in consumer tests that need controlled
        /// flag values (e.g. queue-function flag-gate tests).
        /// </para>
        /// </summary>
        public virtual async Task<AdminConfiguration> GetConfigurationAsync()
        {
            if (_cache.TryGetValue(CacheKey, out AdminConfiguration? cachedConfig) && cachedConfig != null)
            {
                return cachedConfig;
            }

            var load = _inFlight.GetOrAdd(CacheKey, _ => new Lazy<Task<AdminConfiguration>>(LoadAndCacheAsync));
            try
            {
                return await load.Value;
            }
            finally
            {
                _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<AdminConfiguration>>>(CacheKey, load));
            }
        }

        private async Task<AdminConfiguration> LoadAndCacheAsync()
        {
            try
            {
                // Load from repository
                var config = await _configRepo.GetAdminConfigurationAsync();

                if (config != null)
                {
                    _cache.Set(CacheKey, config, CacheDuration);
                    return config;
                }

                // Configuration not found - create and save default immediately
                _logger.LogInformation("Admin configuration not found, creating and saving default configuration");
                var defaultConfig = AdminConfiguration.CreateDefault();

                try
                {
                    // Create-only: a concurrent first write (or a row this read missed) is never replaced.
                    await _configRepo.CreateAdminConfigurationIfMissingAsync(defaultConfig);

                    _cache.Set(CacheKey, defaultConfig, CacheDuration);

                    _logger.LogInformation("Default admin configuration created and saved");
                }
                catch (Exception saveEx)
                {
                    _logger.LogError(saveEx, "Failed to save default admin configuration");
                }

                return defaultConfig;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading admin configuration");
                // Return default on error (fail-open)
                return AdminConfiguration.CreateDefault();
            }
        }

        /// <summary>
        /// Cache-bypassing read of <see cref="AdminConfiguration.SessionDeletionKillSwitch"/>
        /// (plan §5 PR5 finding 1). The general-purpose <see cref="GetConfigurationAsync"/>
        /// caches for 5 minutes per instance; that's wrong for an *emergency* switch — a
        /// flip-ON would not be honored across scaled-out Function-host instances until each
        /// one's cache expires independently. This helper goes straight to the repository so
        /// every call observes the current row.
        /// <para>
        /// <b>Fail-CLOSED on storage error:</b> if the repo throws, we return <c>true</c>
        /// (treat as kill-switch active). For an emergency switch, blocking new deletes on a
        /// transient storage failure is the safe default; the alternative would be silently
        /// failing to honor an in-progress operator action during the incident the switch was
        /// flipped to mitigate.
        /// </para>
        /// <para>
        /// Virtual so tests can mock it without going through the repository.
        /// </para>
        /// </summary>
        public virtual async Task<bool> IsSessionDeletionKillSwitchActiveAsync()
        {
            try
            {
                var config = await _configRepo.GetAdminConfigurationAsync();
                return config?.SessionDeletionKillSwitch ?? false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to read SessionDeletionKillSwitch from repository; failing CLOSED (treating as active) — plan §5 PR5 finding 1");
                return true;
            }
        }

        /// <summary>
        /// Cache-bypassing read of <see cref="AdminConfiguration.AutoApproveNewTenants"/> for the
        /// tenant-auto-approve queue worker. The 5-minute cache of
        /// <see cref="GetConfigurationAsync"/> is wrong here: when the operator flips auto-approve
        /// OFF (e.g. on abuse), in-flight queue messages must observe the new value immediately —
        /// not keep auto-activating tenants for up to 5 more minutes per instance.
        /// <para>
        /// <b>Fail-CLOSED on storage error:</b> returns <c>false</c> (treat as auto-approve
        /// disabled). The worker then drops the message, so a transient read failure degrades
        /// to manual vetting — the tenant stays visible on the waitlist and can never be
        /// activated by accident.
        /// </para>
        /// <para>Virtual so tests can mock it without going through the repository.</para>
        /// </summary>
        public virtual async Task<bool> IsAutoApproveNewTenantsEnabledAsync()
        {
            try
            {
                var config = await _configRepo.GetAdminConfigurationAsync();
                return config?.AutoApproveNewTenants ?? false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to read AutoApproveNewTenants from repository; failing CLOSED (treating as disabled)");
                return false;
            }
        }

        /// <summary>
        /// Cache-bypassing read of <see cref="AdminConfiguration.SelfServiceAppHomingEnabled"/>.
        /// This flag is the kill switch for the dual app-reg self-service homing flip (consent
        /// funnel + auto-flip + tenant-admin manual flip): when the operator turns it off, the
        /// very next consent-url/consent-status/access-check call must observe the change — the
        /// 5-minute cache of <see cref="GetConfigurationAsync"/> would keep flipping tenants.
        /// <para>
        /// <b>Fail-CLOSED on storage error:</b> returns <c>false</c> (self-service disabled).
        /// Consent flows then keep targeting the tenant's homed app and no flip happens — the
        /// kill switch wins over a storage blip.
        /// </para>
        /// <para>Virtual so tests can mock it without going through the repository.</para>
        /// </summary>
        public virtual async Task<bool> IsSelfServiceAppHomingEnabledAsync()
        {
            try
            {
                var config = await _configRepo.GetAdminConfigurationAsync();
                return config?.SelfServiceAppHomingEnabled ?? false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to read SelfServiceAppHomingEnabled from repository; failing CLOSED (treating as disabled)");
                return false;
            }
        }

        /// <summary>
        /// Changes the admin configuration through the repository's changed-columns write (D-285):
        /// fresh read, <paramref name="mutate"/> on a copy, only the columns it changed are written.
        /// Never pass a configuration object around to save it — a cached or page-loaded copy is
        /// exactly what used to revert other writers' changes. After a write it drops the copy of
        /// this process and tells the other processes to drop theirs
        /// (<see cref="CacheSignalArea.AdminConfiguration"/>).
        /// </summary>
        public virtual async Task<AdminConfigurationUpdateResult> UpdateAsync(
            Func<AdminConfiguration, string?> mutate, string updatedBy, string? source = null)
        {
            var result = await _configRepo.UpdateAdminConfigurationAsync(mutate, updatedBy, source);
            if (result.Error == null && result.ChangedColumns.Count > 0)
            {
                DropCachedCopy();
                await Signals.RaiseAsync(CacheSignalArea.AdminConfiguration, CacheSignalScope.All);
                _logger.LogInformation(
                    "Admin configuration changed by {UpdatedBy}: {Columns}",
                    updatedBy, string.Join(", ", result.ChangedColumns));
            }
            return result;
        }

        /// <summary>
        /// Drops the copy of THIS process only, so the next read loads the stored row; true when there
        /// was one. What a change signal of another process does here; the one writer is
        /// <see cref="UpdateAsync"/>.
        /// </summary>
        internal bool DropCachedCopy()
        {
            var held = _cache.TryGetValue(CacheKey, out _);
            _cache.Remove(CacheKey);
            _inFlight.TryRemove(CacheKey, out _);
            return held;
        }
    }
}
