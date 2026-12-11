using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;
using System.Linq;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Service for managing IME log patterns (regex patterns for IME log parsing).
    /// Merges global built-in patterns with tenant-specific overrides.
    /// </summary>
    public class ImeLogPatternService
    {
        private readonly IRuleRepository _ruleRepo;
        private readonly ILogger<ImeLogPatternService> _logger;
        private volatile bool _seeded = false;
        private readonly SemaphoreSlim _seedGate = new(1, 1);
        private readonly BackendBuildInfo? _buildInfo;

        /// <summary>
        /// What this app does. Only the app that does the background work reconciles the embedded
        /// catalogue with the table (<see cref="BackendRoleSetting.DoesBackgroundWork"/>): two apps on
        /// different builds would keep rewriting and sunsetting each other's rules. A property, so a
        /// test sets it without the process-wide setting.
        /// </summary>
        internal BackendRole Role { get; init; } = BackendRoleSetting.Current;

        /// <summary>
        /// Lets a run that writes many rows of a catalogue announce the change once at its end
        /// instead of once per row (<see cref="ICacheSignals.BeginBatch"/>). The rows themselves
        /// raise their signals where they are stored. A property, so a test hands its own in.
        /// </summary>
        internal ICacheSignals Signals { get; init; } = CacheSignals.Process;

        public ImeLogPatternService(IRuleRepository ruleRepo, ILogger<ImeLogPatternService> logger, BackendBuildInfo? buildInfo = null)
        {
            _ruleRepo = ruleRepo;
            _logger = logger;
            _buildInfo = buildInfo;
        }

        /// <summary>
        /// Gets all active IME log patterns for a tenant.
        /// Merges global built-in patterns with tenant-specific overrides.
        /// </summary>
        public async Task<List<ImeLogPattern>> GetActivePatternsForTenantAsync(string tenantId)
        {
            var merged = await LoadMergedPatternsAsync(tenantId);
            return merged.Where(p => p.Enabled).ToList();
        }

        /// <summary>
        /// Gets all IME log patterns for a tenant (including disabled) for portal display.
        /// </summary>
        public Task<List<ImeLogPattern>> GetAllPatternsForTenantAsync(string tenantId)
            => LoadMergedPatternsAsync(tenantId);

        /// <summary>
        /// The shipped catalog as the agents receive it: the seeded <c>global</c> partition
        /// (per-instance repository cache). The pattern-drift loop reads this, never the embedded
        /// resource, so the health view and the ingest filter follow every reseed.
        /// </summary>
        public async Task<List<ImeLogPattern>> GetGlobalCatalogAsync()
        {
            await EnsureBuiltInPatternsSeededAsync();
            return await _ruleRepo.GetImeLogPatternsAsync("global");
        }

        /// <summary>Which reseed last wrote the global catalog, if any was stamped.</summary>
        public Task<RuleCatalogStamp?> GetCatalogStampAsync()
            => _ruleRepo.GetRuleCatalogStampAsync(RuleCatalogStamp.KindIme);

        /// <summary>
        /// Global built-in patterns with the tenant's overrides applied (same PatternId wins),
        /// followed by the tenant's custom patterns. The global and tenant partitions are read
        /// concurrently; both come from the repository's per-instance catalog cache.
        /// </summary>
        private async Task<List<ImeLogPattern>> LoadMergedPatternsAsync(string tenantId)
        {
            await EnsureBuiltInPatternsSeededAsync();

            var globalTask = _ruleRepo.GetImeLogPatternsAsync("global");
            var tenantTask = _ruleRepo.GetImeLogPatternsAsync(tenantId);
            await Task.WhenAll(globalTask, tenantTask);

            var globalPatterns = await globalTask;
            var tenantOverrides = (await tenantTask).ToDictionary(p => p.PatternId, p => p);

            var mergedPatterns = new List<ImeLogPattern>(globalPatterns.Count + tenantOverrides.Count);

            foreach (var globalPattern in globalPatterns)
            {
                if (tenantOverrides.TryGetValue(globalPattern.PatternId, out var tenantOverride))
                {
                    mergedPatterns.Add(tenantOverride);
                    tenantOverrides.Remove(globalPattern.PatternId);
                }
                else
                {
                    mergedPatterns.Add(globalPattern);
                }
            }

            foreach (var customPattern in tenantOverrides.Values)
            {
                mergedPatterns.Add(customPattern);
            }

            return mergedPatterns;
        }

        /// <summary>
        /// Creates a custom IME log pattern for a tenant.
        /// </summary>
        public async Task<bool> CreatePatternAsync(string tenantId, ImeLogPattern pattern)
        {
            pattern.IsBuiltIn = false;
            return await _ruleRepo.StoreImeLogPatternAsync(pattern, tenantId);
        }

        /// <summary>
        /// Updates an IME log pattern (enable/disable or modify).
        /// For built-in patterns, creates a tenant override.
        /// </summary>
        public async Task<bool> UpdatePatternAsync(string tenantId, ImeLogPattern pattern)
        {
            return await _ruleRepo.StoreImeLogPatternAsync(pattern, tenantId);
        }

        /// <summary>
        /// Updates a built-in IME log pattern globally (Global Admin only).
        /// Modifies the global definition that all tenants inherit.
        /// </summary>
        public async Task<bool> UpdateGlobalPatternAsync(ImeLogPattern pattern)
        {
            pattern.IsBuiltIn = true;
            return await _ruleRepo.StoreImeLogPatternAsync(pattern, "global");
        }

        /// <summary>
        /// Deletes a custom IME log pattern (cannot delete built-in patterns).
        /// </summary>
        public async Task<bool> DeletePatternAsync(string tenantId, string patternId)
        {
            return await _ruleRepo.DeleteImeLogPatternAsync(tenantId, patternId);
        }

        /// <summary>
        /// Deletes a built-in IME log pattern from the global partition (Global Admin only).
        /// </summary>
        public async Task<bool> DeleteGlobalPatternAsync(string patternId)
        {
            _seeded = false;
            return await _ruleRepo.DeleteImeLogPatternAsync("global", patternId);
        }

        /// <summary>
        /// Re-imports all built-in IME log patterns into the global partition.
        /// Deletes old global built-in patterns and writes current code definitions.
        /// </summary>
        public async Task<(int deleted, int written)> ReseedBuiltInPatternsAsync()
        {
            _logger.LogInformation("Reseeding built-in IME log patterns (full re-import)...");
            await using var signalBatch = Signals.BeginBatch();

            var existingGlobalPatterns = await _ruleRepo.GetImeLogPatternsAsync("global");

            var deleted = 0;
            foreach (var pattern in existingGlobalPatterns.Where(p => p.IsBuiltIn))
            {
                await _ruleRepo.DeleteImeLogPatternAsync("global", pattern.PatternId);
                deleted++;
            }
            _logger.LogInformation($"Deleted {deleted} old global built-in IME log patterns");

            var builtInPatterns = BuiltInImeLogPatterns.GetAll();
            foreach (var pattern in builtInPatterns)
            {
                pattern.IsBuiltIn = true;
                await _ruleRepo.StoreImeLogPatternAsync(pattern, "global");
            }
            _logger.LogInformation($"Written {builtInPatterns.Count} built-in IME log patterns from code");
            await _ruleRepo.SetRuleCatalogStampAsync(RuleCatalogSeedGate.Stamp(RuleCatalogStamp.KindIme, RuleCatalogStamp.SourceEmbedded, builtInPatterns.Count));

            _seeded = false;

            return (deleted, builtInPatterns.Count);
        }

        /// <summary>
        /// Seeds built-in IME log patterns if not already done.
        /// Also updates existing built-in patterns when the code definitions change.
        /// Single-flight (see GatherRuleService.EnsureBuiltInRulesSeededAsync): only one of a fresh
        /// instance's concurrent first callers runs the compare, the rest wait on the gate.
        /// </summary>
        private async Task EnsureBuiltInPatternsSeededAsync()
        {
            if (_seeded || !Role.DoesBackgroundWork()) return;

            await _seedGate.WaitAsync();
            try
            {
                if (_seeded) return;
                await SeedBuiltInPatternsCoreAsync();
            }
            finally
            {
                _seedGate.Release();
            }
        }

        private async Task SeedBuiltInPatternsCoreAsync()
        {
            await using var signalBatch = Signals.BeginBatch();
            var existingPatterns = await _ruleRepo.GetImeLogPatternsAsync("global");
            var builtInPatterns = BuiltInImeLogPatterns.GetAll();

            if (existingPatterns.Count == 0)
            {
                _logger.LogInformation("Seeding built-in IME log patterns...");
                foreach (var pattern in builtInPatterns)
                {
                    pattern.IsBuiltIn = true;
                    await _ruleRepo.StoreImeLogPatternAsync(pattern, "global");
                }
                _logger.LogInformation($"Seeded {builtInPatterns.Count} built-in IME log patterns");
            }
            else
            {
                // A GitHub reseed newer than this build owns the table: the embedded catalog is
                // the older source (RuleCatalogSeedGate).
                if (!await RuleCatalogSeedGate.AllowedAsync(_ruleRepo, _buildInfo, RuleCatalogStamp.KindIme, _logger))
                {
                    _seeded = true;
                    return;
                }

                var existingLookup = existingPatterns.ToDictionary(p => p.PatternId, p => p);
                var updated = 0;

                foreach (var pattern in builtInPatterns)
                {
                    pattern.IsBuiltIn = true;
                    if (existingLookup.TryGetValue(pattern.PatternId, out var existing))
                    {
                        if (existing.Pattern != pattern.Pattern || existing.Action != pattern.Action
                            || existing.Category != pattern.Category || existing.Description != pattern.Description
                            || existing.Enabled != pattern.Enabled
                            || !ParametersEqual(existing.Parameters, pattern.Parameters))
                        {
                            await _ruleRepo.StoreImeLogPatternAsync(pattern, "global");
                            updated++;
                        }
                    }
                    else
                    {
                        await _ruleRepo.StoreImeLogPatternAsync(pattern, "global");
                        updated++;
                    }
                }

                if (updated > 0)
                {
                    _logger.LogInformation($"Updated {updated} built-in IME log patterns from code definitions");
                }

                // Sunset: built-in rows the embedded catalog no longer ships. Patterns carry no
                // per-tenant RuleState, so this is a plain delete (the gather/analyze sunset minus
                // the GC). A failed delete leaves _seeded=false so the next call retries.
                var catalogIds = new HashSet<string>(builtInPatterns.Select(p => p.PatternId), StringComparer.OrdinalIgnoreCase);
                var sunset = existingPatterns.Where(p => p.IsBuiltIn && !catalogIds.Contains(p.PatternId)).ToList();
                var sunsetFailed = 0;
                foreach (var pattern in sunset)
                {
                    if (!await _ruleRepo.DeleteImeLogPatternAsync("global", pattern.PatternId)) sunsetFailed++;
                }
                if (sunset.Count > 0)
                {
                    _logger.LogInformation("Sunset {Count} built-in IME log pattern(s) no longer in the embedded catalog ({Failed} failed)", sunset.Count, sunsetFailed);
                }
                if (sunsetFailed > 0) return;
            }

            _seeded = true;
        }

        private static bool ParametersEqual(Dictionary<string, string>? a, Dictionary<string, string>? b)
        {
            if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
            if (a == null || b == null) return true;

            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var value) || value != kv.Value) return false;
            }

            return true;
        }
    }
}
