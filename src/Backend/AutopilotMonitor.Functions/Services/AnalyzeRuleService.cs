using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Service for managing analyze rules (how to interpret collected events)
    /// Merges global built-in/community rules with tenant-specific custom rules.
    /// Enabled/disabled state for built-in and community rules is stored separately
    /// in the RuleStates table, so rule definitions can be updated centrally without
    /// losing per-tenant enabled/disabled preferences.
    /// </summary>
    /// <summary>
    /// Outcome of <see cref="AnalyzeRuleService.ProcessSunsetRuleAsync"/>. Callers use
    /// this to decide whether the seed cycle is fully consistent (only
    /// <see cref="Completed"/>) or whether a retry on the next cycle is needed (any
    /// other value). Order of the failure values mirrors the safe-state → GC → delete
    /// sequence — earlier failures indicate less state was changed.
    /// </summary>
    public enum SunsetOutcome
    {
        /// <summary>Safe-state, orphan-GC, and global-delete all succeeded.</summary>
        Completed,
        /// <summary>Safe-state (set global Enabled=false) failed. No GC or delete attempted. Rule keeps whatever Enabled value it had before — at worst this leaves it active, never silently flipping a tenant opt-out.</summary>
        SkippedOnSafeStateFailure,
        /// <summary>Safe-state succeeded, but the cross-tenant orphan-GC failed (per-row or enumeration). Global rule stays as Enabled=false so for the typical default-disabled sunset case the rule is already effectively dead; default-enabled sunsets are also safe because tenant opt-outs still win over the new Enabled=false global default until the GC retry deletes them next cycle.</summary>
        SkippedOnGcFailure,
        /// <summary>Safe-state + GC succeeded, but the global tombstone delete failed. Rule is effectively dead (no tenant overrides, global Enabled=false); next seed cycle will retry the tombstone.</summary>
        SkippedOnGlobalDeleteFailure,
    }

    public class AnalyzeRuleService
    {
        private readonly IRuleRepository _ruleRepo;
        private readonly ILogger<AnalyzeRuleService> _logger;
        private bool _seeded = false;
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

        // Cached set of currently-shipped built-in rule IDs from
        // <see cref="BuiltInAnalyzeRules.GetAll"/>. Used by the runtime sunset filter
        // in <see cref="GetAllRulesForTenantAsync"/> to hide rules whose code definition
        // has been removed but whose DB row hasn't been tombstoned yet (sunset GC may
        // still be retrying). The set is the source of truth for "what the code expects
        // to exist" — same input that drives the seed diff. Lazy-initialised on first
        // read; never invalidated because the embedded resource is immutable per
        // deployed binary.
        private HashSet<string>? _liveCatalogIds;
        private readonly object _liveCatalogLock = new();

        // Current presentations of the global rules for the read-time fallback in
        // AttachCurrentPresentationsAsync. A reseed or edit shows up on legacy rows after the TTL.
        private static readonly TimeSpan PresentationCacheTtl = TimeSpan.FromMinutes(5);
        private readonly SingleFlightCache<IReadOnlyDictionary<string, RulePresentation>> _presentationCache = new(maxEntries: 1);

        public AnalyzeRuleService(IRuleRepository ruleRepo, ILogger<AnalyzeRuleService> logger, BackendBuildInfo? buildInfo = null)
        {
            _ruleRepo = ruleRepo;
            _logger = logger;
            _buildInfo = buildInfo;
        }

        /// <summary>
        /// Parses a RuleState's notify-channel-id JSON array. Fail-soft: null/malformed → null
        /// (no targets → no notification), mirroring the "absent column = no preference" contract.
        /// </summary>
        private static List<string>? ParseChannelIds(string? json)
        {
            if (string.IsNullOrEmpty(json))
                return null;
            try
            {
                return JsonConvert.DeserializeObject<List<string>>(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Lazy accessor for the currently-shipped built-in rule ID set. Pulled out
        /// because <see cref="BuiltInAnalyzeRules.GetAll"/> re-deserialises the embedded
        /// JSON on every call — caching the resulting HashSet on the service instance
        /// is materially cheaper for the hot read path.
        /// </summary>
        private HashSet<string> LiveCatalogIds
        {
            get
            {
                if (_liveCatalogIds != null) return _liveCatalogIds;
                lock (_liveCatalogLock)
                {
                    _liveCatalogIds ??= BuiltInAnalyzeRules.GetAll()
                        .Select(r => r.RuleId)
                        .ToHashSet(StringComparer.Ordinal);
                }
                return _liveCatalogIds;
            }
        }

        /// <summary>
        /// Drives the sunset sequence for a single built-in / community rule that is no
        /// longer in the code catalog. Three steps, executed in order, with strict
        /// "later step requires earlier success" semantics so a partial failure can
        /// never silently flip a tenant's enabled/disabled preference for the rule:
        /// <list type="number">
        ///   <item><b>Safe-state</b>: re-write the global row with
        ///     <c>Enabled = false</c> and <c>MarkSessionAsFailedDefault = false</c>.
        ///     Defends future default-ENABLED sunset rules: even if the next two
        ///     steps fail, the global default is now off, so tenants with
        ///     <c>RuleState{Enabled=false}</c> (explicit opt-outs) keep their opt-out
        ///     behaviour (override matches global default, both off).</item>
        ///   <item><b>Orphan GC</b>: delete every per-tenant <c>RuleState</c> row whose
        ///     RowKey matches the sunset rule. Skipped if safe-state failed — we never
        ///     destroy tenant state before the global default has been neutralised.</item>
        ///   <item><b>Tombstone</b>: delete the global rule row. Skipped if GC reported
        ///     any failures, so the rule remains in the sunset diff for the next seed
        ///     cycle's retry.</item>
        /// </list>
        /// </summary>
        /// <param name="rule">The current global rule object (will be mutated by the
        /// safe-state step; callers should not reuse it).</param>
        /// <returns>An outcome + count of orphan RuleState rows that this attempt
        /// actually deleted (always &gt;= 0). The count surfaces partial progress even
        /// on a <see cref="SunsetOutcome.SkippedOnGcFailure"/> result so operators can
        /// see the rule getting cleaned up across cycles.</returns>
        public async Task<(SunsetOutcome outcome, int orphanStatesGcd)> ProcessSunsetRuleAsync(AnalyzeRule rule)
        {
            // Step 1: safe-state. Neutralise the global default first so any orphan
            // state we fail to clean below is harmless.
            rule.Enabled = false;
            rule.MarkSessionAsFailedDefault = false;
            rule.UpdatedAt = DateTime.UtcNow;
            var safeStateOk = await _ruleRepo.StoreAnalyzeRuleAsync(rule, "global");
            if (!safeStateOk)
            {
                _logger.LogWarning(
                    "Sunset safe-state write failed for {RuleId}; skipping GC + tombstone, will retry next seed cycle",
                    rule.RuleId);
                return (SunsetOutcome.SkippedOnSafeStateFailure, 0);
            }

            // Step 2: orphan-GC.
            var (gcDeleted, gcFailed) = await _ruleRepo.DeleteRuleStatesForRuleIdAcrossTenantsAsync(rule.RuleId);
            if (gcFailed != 0)
            {
                _logger.LogWarning(
                    "Sunset GC partial failure for {RuleId} (deleted={Deleted}, failed={Failed}); rule is now safe-stated (Enabled=false) globally, will retry GC + tombstone next seed cycle",
                    rule.RuleId, gcDeleted, gcFailed);
                return (SunsetOutcome.SkippedOnGcFailure, gcDeleted);
            }

            // Step 3: tombstone.
            var globalDeleted = await _ruleRepo.DeleteAnalyzeRuleAsync("global", rule.RuleId);
            if (!globalDeleted)
            {
                _logger.LogWarning(
                    "Sunset GC clean but global delete failed for {RuleId}; rule is effectively dead (Enabled=false + no tenant overrides) but the row will be retried next seed cycle",
                    rule.RuleId);
                return (SunsetOutcome.SkippedOnGlobalDeleteFailure, gcDeleted);
            }

            return (SunsetOutcome.Completed, gcDeleted);
        }

        /// <summary>
        /// Gives stored results without a presentation the current presentation of their rule: rows
        /// written before the field existed, or before the rule gained one. Read time only, never
        /// persisted — the stored row stays the snapshot of its evaluation (D-302). Global rules come
        /// from a per-instance cache; tenant custom rules are read when a result needs them.
        /// Fail-soft: a failed lookup leaves the results as they are.
        /// </summary>
        public async Task AttachCurrentPresentationsAsync(string tenantId, IReadOnlyList<RuleResult> results)
        {
            if (!results.Any(r => r.Presentation == null))
                return;

            try
            {
                var global = await _presentationCache.GetOrAddAsync(
                    "global", PresentationCacheTtl, () => LoadPresentationsAsync("global"));
                IReadOnlyDictionary<string, RulePresentation>? tenant = null;

                foreach (var result in results)
                {
                    if (result.Presentation != null)
                        continue;
                    if (global.TryGetValue(result.RuleId, out var presentation))
                    {
                        result.Presentation = presentation;
                        continue;
                    }
                    tenant ??= await LoadPresentationsAsync(tenantId);
                    if (tenant.TryGetValue(result.RuleId, out presentation))
                        result.Presentation = presentation;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Attaching current rule presentations failed for tenant {TenantId}; results returned without them", tenantId);
            }
        }

        private async Task<IReadOnlyDictionary<string, RulePresentation>> LoadPresentationsAsync(string partitionKey)
        {
            var rules = await _ruleRepo.GetAnalyzeRulesAsync(partitionKey);
            var byRule = new Dictionary<string, RulePresentation>(StringComparer.Ordinal);
            foreach (var rule in rules)
            {
                if (rule.Presentation != null)
                    byRule[rule.RuleId] = rule.Presentation;
            }
            return byRule;
        }

        /// <summary>
        /// Gets all active analyze rules for a tenant (enabled only)
        /// </summary>
        public async Task<List<AnalyzeRule>> GetActiveRulesForTenantAsync(string tenantId)
        {
            var rules = await GetAllRulesForTenantAsync(tenantId);
            return rules.Where(r => r.Enabled).ToList();
        }

        /// <summary>
        /// Gets all analyze rules for a tenant (including disabled) for portal display
        /// </summary>
        public async Task<List<AnalyzeRule>> GetAllRulesForTenantAsync(string tenantId)
        {
            await EnsureBuiltInRulesSeededAsync();

            // Global rules: built-in + community (single source of truth for definitions)
            var globalRules = await _ruleRepo.GetAnalyzeRulesAsync("global");

            // Tenant rules: only custom rules (IsBuiltIn=false, IsCommunity=false)
            var tenantRules = await _ruleRepo.GetAnalyzeRulesAsync(tenantId);
            var customRules = tenantRules.Where(r => !r.IsBuiltIn && !r.IsCommunity).ToList();

            // Per-tenant enabled/disabled states for global rules
            var ruleStates = await _ruleRepo.GetRuleStatesAsync(tenantId);

            var mergedRules = new List<AnalyzeRule>();

            // Apply tenant state overrides to global rules.
            //
            // Codex review (Low/Medium): a built-in / community rule that was removed
            // from the code catalog stays in the global table until the sunset GC
            // tombstones it. If the GC is mid-retry (because orphan-state cleanup
            // failed last cycle), a surviving per-tenant RuleState{Enabled=true} would
            // re-enable the rule via the override line below — exactly the
            // "resurrected zombie" behaviour the sunset path is meant to prevent.
            // Closing that window with a runtime filter: rules whose code definition
            // is gone (not in LiveCatalogIds) MUST NOT appear in the merged result,
            // regardless of any tenant override. The DB row stays so the next seed
            // cycle still finds it in the sunset diff and retries the GC.
            //
            // Custom (tenant-authored) rules are never subject to this filter — they
            // live entirely on the tenant partition and aren't part of the built-in
            // catalog at all.
            var liveCatalog = LiveCatalogIds;
            foreach (var rule in globalRules)
            {
                if ((rule.IsBuiltIn || rule.IsCommunity)
                    && !liveCatalog.Contains(rule.RuleId)
                    && !RuleProvenance.IsGitHubAhead(rule.Provenance))
                {
                    // Sunset-pending: code catalog no longer ships this rule. Hide it
                    // so a surviving tenant override can't keep it firing while the
                    // GC retry is in flight. NOT logged on every call — that's noisy.
                    // GitHub-ahead rows (reseeded, not yet in this binary) are exempt — they are
                    // legitimately present, not sunset-pending.
                    continue;
                }

                if (ruleStates.TryGetValue(rule.RuleId, out var state))
                {
                    rule.Enabled = state.Enabled;
                    rule.MarkSessionAsFailed = state.MarkSessionAsFailed;
                    rule.Notify = state.Notify;
                    rule.NotifyChannelIds = ParseChannelIds(state.NotifyChannelIdsJson);
                }
                mergedRules.Add(rule);
            }

            // Tenant custom rules carry their own MarkSessionAsFailedDefault / NotifyDefault /
            // NotifyChannelIds on the rule row; no override needed since the tenant already
            // fully owns the rule definition.
            //
            // Collision guard: tenant-partition rows sharing a RuleId with a merged global
            // rule are legacy debris from the pre-global-partition seeding era (custom rule
            // creation rejects global-id collisions). The global definition wins — merging
            // the stale copy would put the same RuleId in the list twice and break every
            // ToDictionary(r => r.RuleId) consumer downstream.
            var mergedIds = new HashSet<string>(mergedRules.Select(r => r.RuleId), StringComparer.Ordinal);
            foreach (var custom in customRules)
            {
                if (!mergedIds.Add(custom.RuleId))
                {
                    _logger.LogWarning(
                        "Tenant {TenantId} has a stale tenant-partition analyze rule {RuleId} colliding with a global rule — skipping the tenant copy",
                        tenantId, custom.RuleId);
                    continue;
                }
                mergedRules.Add(custom);
            }

            return mergedRules;
        }

        /// <summary>
        /// Creates a custom analyze rule for a tenant.
        /// Throws if a rule with the same ID already exists (global or tenant partition).
        /// Uses point queries (O(1)) instead of loading all rules.
        /// </summary>
        public async Task<bool> CreateRuleAsync(string tenantId, AnalyzeRule rule)
        {
            // The numeric built-in namespace stays closed to tenant rules even when an
            // ID is currently unused — a later built-in with that ID would silently
            // shadow the tenant copy (merge collision guard: global wins).
            if (RuleIdPolicy.IsReservedBuiltInId(rule.RuleId))
            {
                throw new InvalidOperationException(RuleIdPolicy.ReservedMessage(rule.RuleId));
            }

            if (await _ruleRepo.AnalyzeRuleExistsAsync("global", rule.RuleId)
                || await _ruleRepo.AnalyzeRuleExistsAsync(tenantId, rule.RuleId))
            {
                throw new InvalidOperationException($"A rule with ID '{rule.RuleId}' already exists.");
            }

            ValidateEvaluateOn(rule);
            ValidateRelatedDocs(rule);
            ValidatePresentation(rule);
            ValidateShapeLimits(rule);

            rule.IsBuiltIn = false;
            rule.IsCommunity = false;
            rule.CreatedAt = DateTime.UtcNow;
            rule.UpdatedAt = DateTime.UtcNow;
            return await _ruleRepo.StoreAnalyzeRuleAsync(rule, tenantId);
        }

        /// <summary>
        /// Updates an analyze rule.
        /// For built-in/community rules: only the enabled/disabled state is stored (per tenant).
        /// For custom rules: the full rule is updated in the tenant partition.
        /// </summary>
        public async Task<bool> UpdateRuleAsync(string tenantId, AnalyzeRule rule)
        {
            if (rule.IsBuiltIn || rule.IsCommunity)
            {
                var state = new RuleState
                {
                    Enabled = rule.Enabled,
                    MarkSessionAsFailed = rule.MarkSessionAsFailed,
                    Notify = rule.Notify,
                    NotifyChannelIdsJson = rule.NotifyChannelIds is { Count: > 0 }
                        ? JsonConvert.SerializeObject(rule.NotifyChannelIds)
                        : null
                };
                return await _ruleRepo.StoreRuleStateAsync(tenantId, rule.RuleId, state);
            }

            // Custom-rule updates upsert into the tenant partition — without this guard a
            // PUT with a reserved ID (and IsBuiltIn=false) would bypass the create-time check.
            if (RuleIdPolicy.IsReservedBuiltInId(rule.RuleId))
            {
                throw new InvalidOperationException(RuleIdPolicy.ReservedMessage(rule.RuleId));
            }

            ValidateEvaluateOn(rule);
            ValidateRelatedDocs(rule);
            ValidatePresentation(rule);
            ValidateShapeLimits(rule);

            // Custom rules are fully tenant-owned: fold a notify override into the row default
            // (there is no separate RuleState for them) — mirrors how the UI edits Enabled.
            if (rule.Notify.HasValue)
            {
                rule.NotifyDefault = rule.Notify.Value;
                rule.Notify = null;
            }

            var existing = (await _ruleRepo.GetAnalyzeRulesAsync(tenantId))
                .FirstOrDefault(r => r.RuleId == rule.RuleId && !r.IsBuiltIn && !r.IsCommunity);
            if (existing != null)
            {
                rule.CreatedAt = existing.CreatedAt;
                // Author is stamped from the creator's token at create time and is
                // immutable afterwards — updates (incl. cross-tenant GA edits) keep it.
                rule.Author = existing.Author;
            }

            rule.UpdatedAt = DateTime.UtcNow;
            return await _ruleRepo.StoreAnalyzeRuleAsync(rule, tenantId);
        }

        /// <summary>
        /// Creates a tenant custom rule from a template rule, substituting template variables
        /// with tenant-specific values. The original template remains disabled for the tenant.
        /// </summary>
        public async Task<AnalyzeRule> CreateFromTemplateAsync(
            string tenantId,
            string templateRuleId,
            Dictionary<string, string> variableValues,
            string? author = null)
        {
            var allRules = await GetAllRulesForTenantAsync(tenantId);
            var template = allRules.FirstOrDefault(r => r.RuleId == templateRuleId);

            if (template == null)
                throw new InvalidOperationException($"Rule '{templateRuleId}' not found.");

            if (template.TemplateVariables == null || template.TemplateVariables.Count == 0)
                throw new InvalidOperationException($"Rule '{templateRuleId}' is not a template rule.");

            // Check if a custom copy already exists for this tenant (by lineage)
            var existingCopy = allRules.FirstOrDefault(r => r.DerivedFromTemplateRuleId == templateRuleId);
            if (existingCopy != null)
                throw new InvalidOperationException($"A custom copy of '{templateRuleId}' already exists: '{existingCopy.RuleId}'.");

            // Check for RuleId collision via point query (e.g., someone manually created a rule with the same ID)
            var targetRuleId = $"{templateRuleId}-CUSTOM";
            if (await _ruleRepo.AnalyzeRuleExistsAsync("global", targetRuleId)
                || await _ruleRepo.AnalyzeRuleExistsAsync(tenantId, targetRuleId))
                throw new InvalidOperationException($"A rule with ID '{targetRuleId}' already exists. Delete or rename it first.");

            // Validate all template variables have values
            foreach (var tv in template.TemplateVariables)
            {
                if (!variableValues.TryGetValue(tv.Name, out var val) || string.IsNullOrWhiteSpace(val))
                    throw new ArgumentException($"Missing required value for template variable '{tv.Name}'.");
            }

            // Deep-clone the template
            var customRule = JsonConvert.DeserializeObject<AnalyzeRule>(
                JsonConvert.SerializeObject(template))
                ?? throw new InvalidOperationException("Failed to clone template rule.");

            customRule.RuleId = $"{templateRuleId}-CUSTOM";
            customRule.IsBuiltIn = false;
            customRule.IsCommunity = false;
            // The copy is the tenant's rule, not the template author's.
            customRule.Author = string.IsNullOrWhiteSpace(author) ? "Autopilot Monitor" : author!;
            customRule.Enabled = true;
            customRule.DerivedFromTemplateRuleId = templateRuleId;
            customRule.TemplateVariables = new List<TemplateVariable>();
            customRule.CreatedAt = DateTime.UtcNow;
            customRule.UpdatedAt = DateTime.UtcNow;

            // Substitute variable values into conditions
            foreach (var tv in template.TemplateVariables)
            {
                var userValue = variableValues[tv.Name];

                if (tv.ConditionIndex < 0 || tv.ConditionIndex >= customRule.Conditions.Count)
                {
                    _logger.LogWarning("Template variable '{Name}' has invalid conditionIndex {Index}", tv.Name, tv.ConditionIndex);
                    continue;
                }

                var condition = customRule.Conditions[tv.ConditionIndex];
                switch (tv.Field?.ToLowerInvariant())
                {
                    case "value": condition.Value = userValue; break;
                    case "eventtype": condition.EventType = userValue; break;
                    case "datafield": condition.DataField = userValue; break;
                    case "eventafiltervalue": condition.EventAFilterValue = userValue; break;
                    default:
                        _logger.LogWarning("Template variable '{Name}' has unknown field '{Field}'", tv.Name, tv.Field);
                        break;
                }
            }

            // A template variable can carry the tenant's own regex (ANALYZE-SEC-006's allow-list).
            ValidateShapeLimits(customRule);

            // Store the custom rule in the tenant partition
            var success = await _ruleRepo.StoreAnalyzeRuleAsync(customRule, tenantId);
            if (!success)
                throw new InvalidOperationException("Failed to store custom rule.");

            // Ensure the template rule is disabled for this tenant
            await _ruleRepo.StoreRuleStateAsync(tenantId, templateRuleId, new RuleState { Enabled = false });

            _logger.LogInformation("Created custom rule '{CustomRuleId}' from template '{TemplateRuleId}' for tenant '{TenantId}'",
                customRule.RuleId, templateRuleId, tenantId);

            return customRule;
        }

        /// <summary>
        /// Deletes an analyze rule.
        /// For built-in/community rules: removes the tenant's state override (resets to rule default).
        /// For custom rules: deletes the rule from the tenant partition.
        /// </summary>
        public async Task<bool> DeleteRuleAsync(string tenantId, AnalyzeRule rule)
        {
            if (rule.IsBuiltIn || rule.IsCommunity)
            {
                return await _ruleRepo.DeleteRuleStateAsync(tenantId, rule.RuleId);
            }

            return await _ruleRepo.DeleteAnalyzeRuleAsync(tenantId, rule.RuleId);
        }

        /// <summary>
        /// Re-imports all built-in analyze rules into the global partition. The previous
        /// "delete all built-ins, then re-import" approach is preserved for the rules
        /// that survive the new catalog; for SUNSET rules (existed in DB as built-in but
        /// no longer in <see cref="BuiltInAnalyzeRules"/>) the sequence is inverted —
        /// orphan-state GC first, global delete only on a clean GC — so a partial
        /// failure leaves the rule in the diff to be retried on the next seed cycle.
        /// <para>
        /// Returns <c>(deleted, written, orphanStatesGcd)</c> so the admin endpoint can
        /// surface the cleanup count to the operator.
        /// </para>
        /// </summary>
        public async Task<(int deleted, int written, int orphanStatesGcd)> ReseedBuiltInRulesAsync()
        {
            _logger.LogInformation("Reseeding built-in analyze rules (full re-import)...");
            await using var signalBatch = Signals.BeginBatch();

            var existingGlobalRules = await _ruleRepo.GetAnalyzeRulesAsync("global");
            var builtInRules = BuiltInAnalyzeRules.GetAll();
            var newCatalogIds = builtInRules.Select(r => r.RuleId).ToHashSet(StringComparer.Ordinal);

            // Survivors: existing built-ins that ARE in the new catalog — these get the
            // legacy "delete then re-write" treatment (preserves UpdatedAt etc.).
            // Sunset:   existing built-ins NOT in the new catalog — these get the
            // retry-safe "GC first, global delete on clean GC" treatment.
            foreach (var r in builtInRules) r.Provenance = RuleProvenance.Embedded;

            var survivors = existingGlobalRules.Where(r => r.IsBuiltIn && newCatalogIds.Contains(r.RuleId)).ToList();
            // GitHub-ahead rows are exempt: this embedded reseed is not authoritative for them.
            var sunset = existingGlobalRules.Where(r => r.IsBuiltIn && !newCatalogIds.Contains(r.RuleId)
                                                        && !RuleProvenance.IsGitHubAhead(r.Provenance)).ToList();

            var deleted = 0;

            // Survivor path: same as before — delete then write.
            foreach (var rule in survivors)
            {
                await _ruleRepo.DeleteAnalyzeRuleAsync("global", rule.RuleId);
                deleted++;
            }

            // Sunset path: full safe-state -> GC -> tombstone sequence via the shared
            // helper. Each rule that reaches Completed contributes one to `deleted`.
            // Partial-failure paths leave the global row in place for the next cycle.
            var orphanStatesGcd = 0;
            var outcomeCounts = new Dictionary<SunsetOutcome, int>();
            foreach (var sunsetRule in sunset)
            {
                var (outcome, gcd) = await ProcessSunsetRuleAsync(sunsetRule);
                orphanStatesGcd += gcd;
                outcomeCounts[outcome] = outcomeCounts.GetValueOrDefault(outcome) + 1;
                if (outcome == SunsetOutcome.Completed)
                    deleted++;
            }

            _logger.LogInformation(
                "Reseed analyze rules: {Deleted} rows deleted, {Survivors} survivors, {Sunset} sunset (outcomes {Outcomes}, orphan states removed={OrphanGcd})",
                deleted, survivors.Count, sunset.Count, FormatOutcomes(outcomeCounts), orphanStatesGcd);

            foreach (var rule in builtInRules)
            {
                await _ruleRepo.StoreAnalyzeRuleAsync(rule, "global");
            }
            _logger.LogInformation($"Written {builtInRules.Count} built-in analyze rules from code");
            await _ruleRepo.SetRuleCatalogStampAsync(RuleCatalogSeedGate.Stamp(RuleCatalogStamp.KindAnalyze, RuleCatalogStamp.SourceEmbedded, builtInRules.Count));

            _seeded = false;

            return (deleted, builtInRules.Count, orphanStatesGcd);
        }

        /// <summary>
        /// Seeds built-in analyze rules if not already done. Also updates existing
        /// built-in rules when the code definitions change (version or key fields),
        /// removes built-in rules that no longer exist in the code (sunset), and GCs
        /// per-tenant RuleState rows for sunset rules so no orphan overrides linger.
        /// </summary>
        private async Task EnsureBuiltInRulesSeededAsync()
        {
            if (_seeded || !Role.DoesBackgroundWork()) return;

            await using var signalBatch = Signals.BeginBatch();
            var existingRules = await _ruleRepo.GetAnalyzeRulesAsync("global");
            var builtInRules = BuiltInAnalyzeRules.GetAll();
            var newCatalogIds = builtInRules.Select(r => r.RuleId).ToHashSet(StringComparer.Ordinal);
            // Everything the embedded binary ships is embedded-provenance — lets the sunset tell
            // "removed from the binary" apart from a GitHub-ahead reseed, and reclaims a formerly
            // GitHub-ahead rule once the binary catches up. See RuleProvenance.
            foreach (var r in builtInRules) r.Provenance = RuleProvenance.Embedded;

            if (existingRules.Count == 0)
            {
                _logger.LogInformation("Seeding built-in analyze rules...");
                foreach (var rule in builtInRules)
                {
                    await _ruleRepo.StoreAnalyzeRuleAsync(rule, "global");
                }
                _logger.LogInformation($"Seeded {builtInRules.Count} built-in analyze rules");
            }
            else
            {
                // A GitHub reseed newer than this build owns the table: the embedded catalog is
                // the older source (RuleCatalogSeedGate).
                if (!await RuleCatalogSeedGate.AllowedAsync(_ruleRepo, _buildInfo, RuleCatalogStamp.KindAnalyze, _logger))
                {
                    _seeded = true;
                    return;
                }

                var existingLookup = existingRules.ToDictionary(r => r.RuleId, r => r);
                var updated = 0;

                foreach (var rule in builtInRules)
                {
                    if (existingLookup.TryGetValue(rule.RuleId, out var existing))
                    {
                        var contentDiffers = !ContentEquivalent(existing, rule);

                        // Protect a GitHub-ahead row the binary hasn't caught up to yet: a GitHub
                        // reseed may have shipped a NEWER version/content for an id the (older) binary
                        // still has embedded. Do NOT overwrite it with the binary's stale definition.
                        // It stays GitHub-ahead until a redeploy makes the embedded content match.
                        if (RuleProvenance.IsGitHubAhead(existing.Provenance) && contentDiffers)
                            continue;

                        // Write on a real content change, OR to reclaim a now-matching GitHub-ahead
                        // row back to embedded provenance (content equal, only provenance differs).
                        if (contentDiffers
                            || !RuleProvenance.AreEquivalent(existing.Provenance, rule.Provenance))
                        {
                            await _ruleRepo.StoreAnalyzeRuleAsync(rule, "global");
                            updated++;
                        }
                    }
                    else
                    {
                        // New built-in rule added in code
                        await _ruleRepo.StoreAnalyzeRuleAsync(rule, "global");
                        updated++;
                    }
                }

                if (updated > 0)
                {
                    _logger.LogInformation($"Updated {updated} built-in analyze rules from code definitions");
                }

                // Sunset detection: rules that existed as built-in but are no longer in
                // the code catalog. ProcessSunsetRuleAsync handles the safe-state -> GC
                // -> tombstone sequence per rule with strict ordering guarantees (see
                // its XML doc). Any non-Completed outcome means there's still work to
                // do — we leave _seeded = false so the next GetAllRulesForTenantAsync
                // call retries the seed without waiting for a process restart.
                var sunsetRules = existingRules
                    .Where(r => r.IsBuiltIn && !newCatalogIds.Contains(r.RuleId)
                                && !RuleProvenance.IsGitHubAhead(r.Provenance))
                    .ToList();

                var allSunsetsClean = true;
                if (sunsetRules.Count > 0)
                {
                    var orphanStatesGcd = 0;
                    var outcomeCounts = new Dictionary<SunsetOutcome, int>();
                    foreach (var sunset in sunsetRules)
                    {
                        var (outcome, gcd) = await ProcessSunsetRuleAsync(sunset);
                        orphanStatesGcd += gcd;
                        outcomeCounts[outcome] = outcomeCounts.GetValueOrDefault(outcome) + 1;
                        if (outcome != SunsetOutcome.Completed)
                            allSunsetsClean = false;
                    }
                    _logger.LogInformation(
                        "Sunset {RuleCount} built-in analyze rule(s); orphan RuleState rows GC'd {OrphanCount}; outcomes {Outcomes}",
                        sunsetRules.Count, orphanStatesGcd, FormatOutcomes(outcomeCounts));
                }

                // Only flip the seed-once flag when EVERY sunset rule reached the
                // Completed terminal. If any was partial, the next call will retry —
                // important on long-running Function-App instances that don't recycle
                // often. (Survivors / new-rule writes above are idempotent: they all
                // go through Upsert and don't churn DB state on retry.)
                if (!allSunsetsClean)
                {
                    _logger.LogInformation("One or more sunset rules did not complete; leaving _seeded=false so the next GetAllRulesForTenantAsync retries.");
                    return;
                }
            }

            _seeded = true;
        }

        /// <summary>
        /// Compact log-friendly rendering of the sunset-outcome histogram. Inline so
        /// the LogInformation site stays readable. Order matches the SunsetOutcome enum
        /// (Completed first, then failures in execution-step order).
        /// </summary>
        private static string FormatOutcomes(Dictionary<SunsetOutcome, int> counts)
        {
            return string.Join(", ",
                Enum.GetValues<SunsetOutcome>()
                    .Where(o => counts.GetValueOrDefault(o) > 0)
                    .Select(o => $"{o}={counts[o]}"));
        }

        /// <summary>
        /// Grammar gate for tenant-authored evaluateOn triggers (create + custom-rule update):
        /// an unparseable trigger must never persist — it would silently never match and read
        /// as "rule doesn't fire" to the author. Event-type EXISTENCE is checked by the MCP
        /// authoring lint (catalog-aware); the server only enforces the shape.
        /// </summary>
        private static void ValidateEvaluateOn(AnalyzeRule rule)
        {
            if (rule.EvaluateOn is not { Count: > 0 })
                return;

            var invalid = rule.EvaluateOn.Where(t => !AnalyzeRuleTriggers.IsValidTrigger(t)).ToList();
            if (invalid.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Invalid evaluateOn trigger(s): {string.Join(", ", invalid)}. " +
                    "Allowed: 'enrollment_end', 'whiteglove_sealed', 'on_event:<event_type>' (lowercase snake_case).");
            }

            // Hard block, not a hint: high-frequency telemetry event types would enqueue an
            // interim analyze run on effectively every ingest batch. The runtime additionally
            // ignores blocked types (AnalyzeRuleTriggers.OnEventTypes), but rejecting the write
            // keeps the author from persisting a trigger that silently never fires.
            var blocked = rule.EvaluateOn
                .Where(t => t != null && t.StartsWith(AnalyzeRuleTriggers.OnEventPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(t => t!.Substring(AnalyzeRuleTriggers.OnEventPrefix.Length).Trim())
                .Where(AnalyzeRuleTriggers.IsBlockedOnEventType)
                .ToList();
            if (blocked.Count > 0)
            {
                throw new InvalidOperationException(
                    $"evaluateOn on_event trigger(s) blocked for high-frequency telemetry event type(s): {string.Join(", ", blocked)}. " +
                    "These occur on nearly every ingest batch and would run analysis continuously — pick a rare, problem-indicating event type.");
            }
        }

        /// <summary>
        /// Related-doc URLs are author-controlled (Tenant Admin) and rendered as anchor hrefs
        /// for every viewer of a fired rule, including cross-tenant Global/MSP admins. Only
        /// absolute http(s) URLs may persist — a stored javascript:/data: URL would be a durable
        /// stored XSS in the portal origin. Entries with an empty URL (the editor's "+ Add Link"
        /// default) are dropped rather than rejected. Throws <see cref="ArgumentException"/>
        /// (mapped to 400 by the function) so the author sees the offending entry.
        /// </summary>
        internal static void ValidateRelatedDocs(AnalyzeRule rule)
        {
            if (rule.RelatedDocs is not { Count: > 0 })
                return;

            rule.RelatedDocs = rule.RelatedDocs
                .Where(d => d != null && !string.IsNullOrWhiteSpace(d.Url))
                .ToList();

            var invalid = rule.RelatedDocs
                .Where(d => !IsAbsoluteHttpUrl(d.Url))
                .Select(d => d.Url.Trim())
                .ToList();
            if (invalid.Count > 0)
            {
                throw new ArgumentException(
                    $"Invalid relatedDocs URL(s): {string.Join(", ", invalid)}. " +
                    "Only absolute http:// or https:// URLs are allowed.");
            }
        }

        /// <summary>
        /// Checks the optional presentation block against the vocabularies and limits the rule schema
        /// declares. The body reader is lenient, so without this a custom rule could store a role or
        /// format no renderer knows. Fact rows left blank by an editor are dropped. Throws
        /// <see cref="ArgumentException"/> (mapped to 400) naming every offending field.
        /// </summary>
        internal static void ValidatePresentation(AnalyzeRule rule)
        {
            var p = rule.Presentation;
            if (p == null)
                return;

            var errors = new List<string>();
            if (!RulePresentationRoles.All.Contains(p.Role))
                errors.Add($"presentation.role '{p.Role}' must be one of: {string.Join(", ", RulePresentationRoles.All)}");
            if (p.Summary != null && !IsTemplateWithin(p.Summary, RulePresentationLimits.SummaryMaxLength))
                errors.Add($"presentation.summary must be 1-{RulePresentationLimits.SummaryMaxLength} characters");

            if (p.Subject != null)
            {
                if (!RuleSubjectKinds.All.Contains(p.Subject.Kind))
                    errors.Add($"presentation.subject.kind '{p.Subject.Kind}' must be one of: {string.Join(", ", RuleSubjectKinds.All)}");
                if (!IsTemplateWithin(p.Subject.Key, RulePresentationLimits.TemplateMaxLength))
                    errors.Add($"presentation.subject.key must be 1-{RulePresentationLimits.TemplateMaxLength} characters");
                if (p.Subject.Name != null && !IsTemplateWithin(p.Subject.Name, RulePresentationLimits.TemplateMaxLength))
                    errors.Add($"presentation.subject.name must be 1-{RulePresentationLimits.TemplateMaxLength} characters");
            }

            if (p.Facts != null)
            {
                p.Facts = p.Facts
                    .Where(f => f != null && !(string.IsNullOrWhiteSpace(f.Label) && string.IsNullOrWhiteSpace(f.Value)))
                    .ToList();
                if (p.Facts.Count > RulePresentationLimits.MaxFacts)
                    errors.Add($"presentation.facts allows at most {RulePresentationLimits.MaxFacts} entries");
                for (var i = 0; i < p.Facts.Count; i++)
                {
                    var fact = p.Facts[i];
                    if (!IsTemplateWithin(fact.Label, RulePresentationLimits.LabelMaxLength))
                        errors.Add($"presentation.facts[{i}].label must be 1-{RulePresentationLimits.LabelMaxLength} characters");
                    if (!IsTemplateWithin(fact.Value, RulePresentationLimits.TemplateMaxLength))
                        errors.Add($"presentation.facts[{i}].value must be 1-{RulePresentationLimits.TemplateMaxLength} characters");
                    if (fact.Format != null && !RuleFactFormats.All.Contains(fact.Format))
                        errors.Add($"presentation.facts[{i}].format '{fact.Format}' must be one of: {string.Join(", ", RuleFactFormats.All)}");
                }
                if (p.Facts.Count == 0)
                    p.Facts = null;
            }

            if (errors.Count > 0)
                throw new ArgumentException("Invalid presentation: " + string.Join("; ", errors));
        }

        private static bool IsTemplateWithin(string? text, int maxLength)
            => !string.IsNullOrWhiteSpace(text) && text.Length <= maxLength;

        /// <summary>
        /// Rejects a rule over the <see cref="AnalyzeRuleLimits"/> with <see cref="ArgumentException"/>
        /// (mapped to 400) naming every offending field. Runs on create, custom-rule update (also the
        /// portal's enable/notify toggles, which send the whole rule) and template copy.
        /// </summary>
        internal static void ValidateShapeLimits(AnalyzeRule rule)
        {
            var errors = ShapeLimitErrors(rule);
            if (errors.Count > 0)
                throw new ArgumentException("Invalid rule: " + string.Join("; ", errors));
        }

        /// <summary>
        /// The size limits of a tenant-authored rule (D-410): the number of conditions and
        /// preconditions, and every value compared with regex or not_regex (condition value,
        /// filter value, event A filter value, precondition value). The length is checked before a
        /// Regex is built; a value within it must then parse. Returns user-facing errors, empty when
        /// the rule fits. One implementation for the dry-run validation and every write path.
        /// </summary>
        internal static List<string> ShapeLimitErrors(AnalyzeRule rule)
        {
            var errors = new List<string>();
            var conditions = rule.Conditions ?? new List<RuleCondition>();
            var preconditions = rule.Preconditions ?? new List<RulePrecondition>();

            if (conditions.Count > AnalyzeRuleLimits.MaxConditions)
                errors.Add($"a rule holds at most {AnalyzeRuleLimits.MaxConditions} conditions (this one has {conditions.Count})");
            if (preconditions.Count > AnalyzeRuleLimits.MaxPreconditions)
                errors.Add($"a rule holds at most {AnalyzeRuleLimits.MaxPreconditions} preconditions (this one has {preconditions.Count})");

            for (var i = 0; i < conditions.Count; i++)
            {
                var c = conditions[i];
                if (c == null) continue;
                CheckRegexValue(errors, $"conditions[{i}].value", c.Operator, c.Value);
                CheckRegexValue(errors, $"conditions[{i}].filterValue", c.FilterOperator, c.FilterValue);
                CheckRegexValue(errors, $"conditions[{i}].eventAFilterValue", c.EventAFilterOperator, c.EventAFilterValue);
            }
            for (var i = 0; i < preconditions.Count; i++)
            {
                var p = preconditions[i];
                if (p == null) continue;
                CheckRegexValue(errors, $"preconditions[{i}].value", p.Operator, p.Value);
            }

            return errors;
        }

        private static void CheckRegexValue(List<string> errors, string label, string? op, string? value)
        {
            if (string.IsNullOrEmpty(value)
                || !(string.Equals(op, "regex", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(op, "not_regex", StringComparison.OrdinalIgnoreCase)))
                return;

            if (value.Length > AnalyzeRuleLimits.MaxRegexLength)
            {
                errors.Add($"{label}: a regex may be at most {AnalyzeRuleLimits.MaxRegexLength} characters (this one has {value.Length})");
                return;
            }

            try
            {
                _ = new Regex(value, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                errors.Add($"{label}: value is not a valid regex: {ex.Message}");
            }
        }

        internal static bool IsAbsoluteHttpUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        /// <summary>
        /// True when two analyze rule definitions are the same content (ignoring provenance / tenant
        /// state / timestamps) — the seed's "did the definition change?" test. Also used by the
        /// GitHub reseed to decide whether a fetched rule is already shipped identically by the binary
        /// (embedded) or is ahead of it (github). One comparison at both sites keeps the ahead/reclaim
        /// handshake consistent. (Same field set as the historical seed diff — Version is the primary
        /// contract; a content change without a Version bump is an authoring anti-pattern.)
        /// </summary>
        internal static bool ContentEquivalent(AnalyzeRule a, AnalyzeRule b)
        {
            return a.Version == b.Version
                && a.Title == b.Title
                && a.Description == b.Description
                && a.Severity == b.Severity
                && a.Trigger == b.Trigger;
        }
    }
}
