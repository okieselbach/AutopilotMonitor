using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Shared.Models;
using Newtonsoft.Json;

namespace AutopilotMonitor.Agent.V2.Core.Configuration
{
    /// <summary>
    /// Fetches and caches remote configuration from the backend API
    /// Provides collector toggles and gather rules to the agent
    /// </summary>
    public class RemoteConfigService : IDisposable
    {
        private readonly BackendApiClient _apiClient;
        private readonly string _tenantId;
        private readonly AgentLogger _logger;
        private readonly string _cacheFilePath;
        private readonly EmergencyReporter _emergencyReporter;
        private readonly AuthFailureTracker _authFailureTracker;

        private AgentConfigResponse _currentConfig;
        private readonly object _configLock = new object();

        /// <summary>
        /// Linear-backoff schedule (seconds) for the initial <see cref="FetchConfigAsync"/> call
        /// when retries are enabled. Sized for the worst real-world cold-start pattern: deploy
        /// triggers ~30-60s Function App spin-up, the first agent fetch hits it, times out, then
        /// the second attempt 10s later usually succeeds. The 60s third attempt covers double
        /// cold-starts (Function App + downstream Table/Blob warm-up). Exposed internal so the
        /// xUnit suite can assert the cadence without hard-coding a copy of the array.
        /// </summary>
        internal static readonly TimeSpan[] InitialFetchRetryBackoff =
        {
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(60),
        };

        /// <summary>
        /// Upper bound for the pre-fetch network-link wait on the initial startup fetch.
        /// Deliberately longer than the registration gate's 15s: the fetch runs FIRST after a
        /// boot-time relaunch, when Wi-Fi may still be associating (802.1X, OOBE), and a fetch
        /// burned into a dead link strands the whole session on built-in defaults — kiosk-tenant
        /// audit 2026-08-24: ~50% of sessions lost their tenant config exactly this way.
        /// </summary>
        internal static readonly TimeSpan InitialFetchNetworkLinkWaitMax = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Gets the current configuration (thread-safe)
        /// </summary>
        public AgentConfigResponse CurrentConfig
        {
            get
            {
                lock (_configLock)
                {
                    return _currentConfig;
                }
            }
        }

        /// <summary>
        /// Outcome of the most recent <see cref="FetchConfigAsync"/> call. Observability
        /// surface so the agent-startup pipeline can emit a wire-visible event when the
        /// fetch fell back — closes the historical blind spot where a cold-start-induced
        /// timeout silently degraded the agent to built-in defaults with no backend trace.
        /// </summary>
        public RemoteConfigFetchOutcome LastFetchOutcome { get; private set; } = RemoteConfigFetchOutcome.NotAttempted;

        /// <summary>Number of HTTP attempts the last fetch consumed (1 on first-shot success, up to <see cref="InitialFetchRetryBackoff"/>.Length+1 with retries).</summary>
        public int LastFetchAttempts { get; private set; }

        /// <summary>Type name of the last terminal exception (e.g. <c>TaskCanceledException</c>, <c>BackendAuthException</c>); null when the fetch succeeded.</summary>
        public string LastFetchFailureType { get; private set; }

        /// <summary>One-line human-readable failure description (Exception.Message, truncated to 512 chars).</summary>
        public string LastFetchFailureMessage { get; private set; }

        /// <summary>HTTP status for auth failures (401/403), null otherwise.</summary>
        public int? LastFetchAuthStatusCode { get; private set; }

        /// <summary>
        /// True once <see cref="TryRecoverConfigAsync"/> replaced a failed startup fetch with a
        /// live config. The <c>LastFetch*</c> properties intentionally keep describing the failed
        /// startup fetch so the wire event can report both the original failure and the recovery.
        /// </summary>
        public bool RecoveredAfterFetchFailure { get; private set; }

        public RemoteConfigService(BackendApiClient apiClient, string tenantId, AgentLogger logger, EmergencyReporter emergencyReporter = null, AuthFailureTracker authFailureTracker = null)
        {
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _tenantId = tenantId ?? throw new ArgumentNullException(nameof(tenantId));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _emergencyReporter = emergencyReporter;
            _authFailureTracker = authFailureTracker;

            var cacheDir = Environment.ExpandEnvironmentVariables(@"%ProgramData%\AutopilotMonitor\Config");
            _cacheFilePath = Path.Combine(cacheDir, "remote-config.json");
        }

        /// <summary>
        /// Fetches the initial configuration from the backend. On transient failures
        /// (network/timeout/5xx — anything that isn't <see cref="BackendAuthException"/>)
        /// retries per <see cref="InitialFetchRetryBackoff"/> when <paramref name="retryOnTransientErrors"/>
        /// is true. Falls back to cached config, then to defaults. Auth failures are
        /// NEVER retried (a 401/403 won't change without an operator action).
        /// <para>
        /// Records the terminal outcome in <see cref="LastFetchOutcome"/>/<see cref="LastFetchFailureType"/>/
        /// <see cref="LastFetchFailureMessage"/>/<see cref="LastFetchAttempts"/> so the startup pipeline can
        /// emit a wire-visible <c>remote_config_fetch_failed</c> event when the fallback path
        /// is taken — closes the blind spot where a cold-start-induced timeout silently
        /// degraded the agent to defaults with no backend trace.
        /// </para>
        /// </summary>
        /// <param name="retryOnTransientErrors">
        /// True for the initial agent-startup fetch (cold-start tolerance is essential).
        /// False for the live ServerAction <c>rotate_config</c> path (a single-attempt
        /// best-effort suffices; retries would block the action handler for ~100 s).
        /// </param>
        public async Task<AgentConfigResponse> FetchConfigAsync(bool retryOnTransientErrors = false)
        {
            LastFetchOutcome = RemoteConfigFetchOutcome.NotAttempted;
            LastFetchAttempts = 0;
            LastFetchFailureType = null;
            LastFetchFailureMessage = null;
            LastFetchAuthStatusCode = null;

            // Initial startup fetch only: give a still-associating NIC a chance to come up
            // before the first attempt. Without this the retry budget (10/30/60s) is burned
            // into a provably dead link — the agent starts at boot, Wi-Fi associates minutes
            // later, and the session runs on defaults although the backend was never the
            // problem. The rotate_config path (retryOnTransientErrors:false) runs mid-session
            // on a proven link and must stay latency-bounded, so it skips the gate.
            if (retryOnTransientErrors)
            {
                try { await WaitForNetworkLinkAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.Debug($"Pre-fetch network wait failed ({ex.Message}) — fetching anyway."); }
            }

            var maxAttempts = retryOnTransientErrors ? InitialFetchRetryBackoff.Length + 1 : 1;
            Exception lastException = null;

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                LastFetchAttempts = attempt;
                try
                {
                    if (attempt == 1)
                        _logger.Debug("Fetching remote configuration from backend...");
                    else
                        _logger.Debug($"Fetching remote configuration from backend (attempt {attempt}/{maxAttempts})...");

                    var config = await CallBackendAsync();

                    if (config != null)
                    {
                        AdoptLiveConfig(config, "fetched");
                        _authFailureTracker?.RecordSuccess();
                        LastFetchOutcome = RemoteConfigFetchOutcome.Succeeded;
                        return config;
                    }

                    _logger.Warning("Remote config fetch returned empty response");
                    lastException = new InvalidOperationException("Remote config fetch returned null");
                    // Empty response is treated as a transient error — fall through to retry.
                }
                catch (BackendAuthException ex)
                {
                    // Auth failures are NOT retryable — 401/403 won't go away with another
                    // attempt; record + bail straight to cache/defaults so an operator can
                    // see the distress signal without 100 s of needless retry delay. A 401/403
                    // from something on the network path is not counted by the tracker; it
                    // reports ClientCertificateNotReceived instead.
                    // A confirmed Graph access loss is no verdict on this device: not counted, no
                    // distress. The registration that follows gets the same answer and ends monitoring.
                    if (ex.IsTenantGraphAccessLost)
                    {
                        _logger.Debug($"Config fetch refused: {ex.Message}");
                    }
                    else
                    {
                        _logger.Warning(ex.IsForeignResponse
                            ? $"Config fetch intercepted on the network path: {ex.Message}"
                            : $"Config fetch authentication failed: {ex.Message}");
                        _authFailureTracker?.RecordFailure(ex.StatusCode, "agent/config", ex.Classification);
                    }
                    lastException = ex;
                    LastFetchAuthStatusCode = ex.StatusCode;
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Warning($"Failed to fetch remote config (attempt {attempt}/{maxAttempts}): {ex.Message}");
                    lastException = ex;

                    // Non-auth failure on FINAL attempt → use authenticated emergency channel.
                    // Earlier attempts are still in the retry budget; don't spam.
                    if (attempt == maxAttempts && _emergencyReporter != null)
                    {
                        _ = _emergencyReporter.TrySendAsync(
                            AgentErrorType.ConfigFetchFailed,
                            ex.Message);
                    }
                }

                // Sleep before the next retry — only if there IS a next attempt.
                if (attempt < maxAttempts)
                {
                    var delay = InitialFetchRetryBackoff[attempt - 1];
                    _logger.Debug($"Retrying remote config fetch in {delay.TotalSeconds:0}s...");
                    try { await DelayBetweenAttemptsAsync(delay); }
                    catch (TaskCanceledException) { break; }
                }
            }

            // Capture failure context for the observability event.
            if (lastException != null)
            {
                LastFetchFailureType = lastException.GetType().Name;
                var msg = lastException.Message ?? string.Empty;
                LastFetchFailureMessage = msg.Length > 512 ? msg.Substring(0, 512) : msg;
            }

            // Fall back to cached config
            var cached = LoadCachedConfig();
            if (cached != null)
            {
                _logger.Info("Using cached remote configuration");
                SetConfig(cached);
                LastFetchOutcome = RemoteConfigFetchOutcome.FromCache;
                return cached;
            }

            // Fall back to built-in defaults (collector/analyzer defaults from the shared
            // model initializers + the compiled-in rule catalogs).
            var defaults = CreateDefaultConfig();
            _logger.Info($"No cached config available, using built-in defaults (ConfigVersion=0, " +
                         $"{defaults.ImeLogPatterns?.Count ?? 0} built-in IME patterns, " +
                         $"{defaults.GatherRules?.Count ?? 0} built-in gather rules)");
            SetConfig(defaults);
            LastFetchOutcome = RemoteConfigFetchOutcome.UsedDefaults;
            return defaults;
        }

        /// <summary>
        /// Single-attempt recovery fetch for a session whose startup fetch failed. Called right
        /// after session registration succeeded — registration proves the backend is reachable,
        /// so the config that Phase 4 could not get is one cheap call away instead of the whole
        /// session being stranded on cache/defaults (only a manual <c>rotate_config</c> action
        /// could rescue it before this existed).
        /// <para>
        /// Unlike <see cref="FetchConfigAsync"/> this does NOT reset the <c>LastFetch*</c>
        /// observability state — those keep describing the failed startup fetch so
        /// <c>remote_config_fetch_failed</c> can report the original failure AND the recovery.
        /// Returns the recovered config, or null when there is nothing to recover (startup fetch
        /// succeeded / never ran) or the recovery attempt itself failed. Never throws.
        /// </para>
        /// </summary>
        public async Task<AgentConfigResponse> TryRecoverConfigAsync()
        {
            if (LastFetchOutcome != RemoteConfigFetchOutcome.FromCache &&
                LastFetchOutcome != RemoteConfigFetchOutcome.UsedDefaults)
                return null;

            try
            {
                _logger.Info("Retrying remote config fetch after successful session registration...");
                var config = await CallBackendAsync().ConfigureAwait(false);
                if (config == null)
                {
                    _logger.Warning("Config recovery fetch returned empty response — keeping fallback config.");
                    return null;
                }

                AdoptLiveConfig(config, "recovered");
                _authFailureTracker?.RecordSuccess();
                RecoveredAfterFetchFailure = true;
                return config;
            }
            catch (Exception ex)
            {
                _logger.Warning($"Config recovery fetch failed ({ex.Message}) — keeping fallback config.");
                return null;
            }
        }

        /// <summary>
        /// The live config named another backend address (<see cref="EndpointMigration.ResolveTarget"/>).
        /// Tries that address once; when it answers with a config the run moves to it and its
        /// config becomes the current one. Returns null, with nothing changed, when it does not.
        /// <para>
        /// The <c>LastFetch*</c> state keeps describing the fetch that delivered the signal: that
        /// fetch was live and succeeded, or there would be no target. Never throws.
        /// </para>
        /// </summary>
        public async Task<AgentConfigResponse> TryMoveToAsync(string target)
        {
            var config = await _apiClient.TryMoveToAsync(_tenantId, target).ConfigureAwait(false);
            if (config == null) return null;

            AdoptLiveConfig(config, "fetched from the named address");
            return config;
        }

        /// <summary>A config of a live fetch becomes the current one and the cached one.</summary>
        private void AdoptLiveConfig(AgentConfigResponse config, string how)
        {
            _logger.Info($"Remote config {how}: ConfigVersion={config.ConfigVersion}, " +
                         $"GatherRules={config.GatherRules?.Count ?? 0}");
            LogCollectorSettings(config.Collectors);
            SetConfig(config);
            CacheConfig(config);
        }

        private void SetConfig(AgentConfigResponse config)
        {
            lock (_configLock)
            {
                _currentConfig = config;
            }
        }

        private void LogCollectorSettings(CollectorConfiguration collectors)
        {
            if (collectors == null) return;

            _logger.Info("  Collector settings:");
            _logger.Info($"    Performance: {(collectors.EnablePerformanceCollector ? "ON" : "OFF")} (interval: {collectors.PerformanceIntervalSeconds}s)");
        }

        // Marked protected virtual so xUnit can swap to in-memory caching and avoid
        // %ProgramData%\AutopilotMonitor\Config\remote-config.json bleeding state
        // between parallel tests (a successful test would otherwise plant a cache that
        // makes subsequent "fail + UsedDefaults" tests resolve to FromCache instead).
        protected virtual void CacheConfig(AgentConfigResponse config)
        {
            try
            {
                var dir = Path.GetDirectoryName(_cacheFilePath);
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                // SECURITY: Never persist security-sensitive fields to disk — they must come
                // from a live backend fetch each cold boot. A one-time MITM during OOBE could
                // otherwise plant attacker-controlled values that survive forever.
                //   - UnrestrictedMode: gate for agent privileged paths
                //   - AllowAgentDowngrade: gate for installing a lower agent version
                //   - LatestAgentExeSha256: backend-advertised EXE hash for runtime integrity
                //     check; a bad cached value would trigger a force-update to attacker bins
                //   - LatestAgentSha256: backend-advertised update ZIP hash; SelfUpdater ranks it
                //     ABOVE the version-v2.json manifest hash, so a planted cached value would
                //     make an attacker ZIP pass integrity verification (or pin the device by
                //     failing every genuine update). Without a live value the updater falls
                //     back to the manifest hash.
                //   - DeviceBlocked/DeviceKillSignal/UnblockAt: kill is only honoured from a
                //     live fetch — a planted cached kill would self-destruct every future
                //     session, a stale cached kill would outlive the admin removing the rule
                //   - MigrateToApiBaseUrl: endpoint re-home is only honoured from a live
                //     fetch — a planted cached URL would silently redirect every future
                //     session's telemetry to an attacker-chosen host
                var liveUnrestricted = config.UnrestrictedMode;
                var liveAllowDowngrade = config.AllowAgentDowngrade;
                var liveExeHash = config.LatestAgentExeSha256;
                var liveZipHash = config.LatestAgentSha256;
                var liveBlocked = config.DeviceBlocked;
                var liveKill = config.DeviceKillSignal;
                var liveUnblockAt = config.UnblockAt;
                var liveMigrateUrl = config.MigrateToApiBaseUrl;
                config.UnrestrictedMode = false;
                config.AllowAgentDowngrade = false;
                config.LatestAgentExeSha256 = null;
                config.LatestAgentSha256 = null;
                config.DeviceBlocked = false;
                config.DeviceKillSignal = false;
                config.UnblockAt = null;
                config.MigrateToApiBaseUrl = null;
                var json = JsonConvert.SerializeObject(config, Formatting.Indented);
                config.UnrestrictedMode = liveUnrestricted;
                config.AllowAgentDowngrade = liveAllowDowngrade;
                config.LatestAgentExeSha256 = liveExeHash;
                config.LatestAgentSha256 = liveZipHash;
                config.DeviceBlocked = liveBlocked;
                config.DeviceKillSignal = liveKill;
                config.UnblockAt = liveUnblockAt;
                config.MigrateToApiBaseUrl = liveMigrateUrl;

                File.WriteAllText(_cacheFilePath, json);
                _logger.Debug("Remote config cached to disk");
            }
            catch (Exception ex)
            {
                _logger.Debug($"Failed to cache remote config: {ex.Message}");
            }
        }

        // protected virtual — see CacheConfig for rationale.
        protected virtual AgentConfigResponse LoadCachedConfig()
        {
            try
            {
                if (File.Exists(_cacheFilePath))
                {
                    var json = File.ReadAllText(_cacheFilePath);
                    var config = JsonConvert.DeserializeObject<AgentConfigResponse>(json);
                    if (config != null)
                    {
                        // SECURITY: Never trust cached security-sensitive fields — always require
                        // a live backend fetch. Defence-in-depth on top of the write-side strip
                        // in CacheConfig so older cache files (or attacker-planted files written
                        // out-of-band) cannot leak attacker-controlled values into runtime.
                        config.UnrestrictedMode = false;
                        config.AllowAgentDowngrade = false;
                        config.LatestAgentExeSha256 = null;
                        config.LatestAgentSha256 = null;
                        config.DeviceBlocked = false;
                        config.DeviceKillSignal = false;
                        config.UnblockAt = null;
                        config.MigrateToApiBaseUrl = null;
                    }
                    return config;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"Failed to load cached config: {ex.Message}");
            }
            return null;
        }

        private AgentConfigResponse CreateDefaultConfig()
        {
            // Everything not set here falls to the shared AgentConfigResponse property
            // initializers — the same values the backend uses as its `??` fallbacks, so the
            // scalar knobs cannot drift. The rule catalogs are the one thing initializers
            // cannot supply: without them the whole IME tracking pipeline is dead, so they
            // come from the compiled-in snapshot of the served catalogs (BuiltInConfigCatalog).
            return new AgentConfigResponse
            {
                ConfigVersion = 0,
                UploadIntervalSeconds = Shared.Constants.DefaultUploadIntervalSeconds,
                SelfDestructOnComplete = true,
                KeepLogFile = false,
                EnableGeoLocation = true,
                EnableImeMatchLog = false,
                EnableGatherRuleDebugLog = false,
                EnableEspContinueAnywayObservation = false,
                Collectors = CollectorConfiguration.CreateDefault(),
                GatherRules = BuiltInConfigCatalog.GetEnabledGatherRules(_logger),
                ImeLogPatterns = BuiltInConfigCatalog.GetEnabledImeLogPatterns(_logger)
            };
        }

        // ============================================================ Test seams ====
        // Two minimal hooks the xUnit suite overrides so it can pin the retry contract
        // (success-on-N-th-attempt + auth-fail-bails-immediately + outcome state) without
        // standing up a real HttpClient OR waiting the 10/30/60 s of the live backoff.

        /// <summary>
        /// Performs the actual <c>GetAgentConfig</c> HTTP call. Production hits the
        /// injected <see cref="BackendApiClient"/>; tests subclass to return canned
        /// responses / throw canned exceptions and assert the retry+outcome machinery
        /// around it.
        /// </summary>
        protected virtual Task<AgentConfigResponse> CallBackendAsync()
            => _apiClient.GetAgentConfigAsync(_tenantId);

        /// <summary>
        /// Awaits the per-attempt backoff. Production sleeps for the supplied
        /// <see cref="InitialFetchRetryBackoff"/> entry; tests subclass to return
        /// immediately so a 3-attempt retry suite finishes in milliseconds instead of
        /// 100 seconds.
        /// </summary>
        protected virtual Task DelayBetweenAttemptsAsync(TimeSpan delay)
            => Task.Delay(delay);

        /// <summary>
        /// Awaits the pre-fetch network-link gate (initial startup fetch only). Production
        /// polls the link-level signal via <see cref="NetworkLinkWait"/> bounded by
        /// <see cref="InitialFetchNetworkLinkWaitMax"/>; tests subclass to record the call
        /// and return immediately.
        /// </summary>
        protected virtual Task WaitForNetworkLinkAsync()
            => NetworkLinkWait.WaitAsync(_logger, InitialFetchNetworkLinkWaitMax, "Remote config fetch");

        public void Dispose()
        {
            // Nothing to dispose
        }
    }

    /// <summary>
    /// Terminal classification of the most recent <see cref="RemoteConfigService.FetchConfigAsync"/>
    /// call. Surfaces what config the agent ended up running with — successful live fetch,
    /// stale cache fall-back, or built-in defaults — so the startup pipeline can emit a
    /// wire-visible event when the fallback path was taken.
    /// </summary>
    public enum RemoteConfigFetchOutcome
    {
        /// <summary>FetchConfigAsync has not been called yet on this instance.</summary>
        NotAttempted = 0,

        /// <summary>Live backend fetch returned a non-null config; agent runs with fresh tenant settings.</summary>
        Succeeded = 1,

        /// <summary>Live fetch failed; previously-cached config was loaded from disk and applied.</summary>
        FromCache = 2,

        /// <summary>Live fetch failed AND no cache available; agent runs with built-in defaults (ConfigVersion=0).</summary>
        UsedDefaults = 3,
    }
}
