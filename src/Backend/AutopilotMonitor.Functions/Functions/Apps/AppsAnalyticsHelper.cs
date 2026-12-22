using System.Collections.Specialized;
using System.Threading;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Functions.Apps
{
    /// <summary>
    /// Shared aggregation logic for the App Dashboard endpoints.
    /// Used by both per-tenant (<see cref="GetAppsListFunction"/>, etc.) and
    /// global-admin (<see cref="GetGlobalAppsListFunction"/>, etc.) variants
    /// so the response shape and maths stay in lockstep.
    /// </summary>
    internal static class AppsAnalyticsHelper
    {
        // ── Query param validation ──────────────────────────────────────────

        /// <summary>
        /// Validates the optional <c>?tenantId=</c> query parameter shared by all
        /// three <c>global/apps/*</c> endpoints. Null / empty is allowed (means
        /// "aggregate across all tenants"); any non-empty value must parse as a GUID.
        /// Returns <c>true</c> when the value is acceptable; otherwise <c>false</c>
        /// (caller should emit a 400).
        /// </summary>
        public static bool IsValidOptionalTenantIdQueryParam(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
                return true;
            return Guid.TryParse(raw, out _);
        }

        /// <summary>
        /// Parses the optional <c>?source=</c> install channel of the per-app endpoints. Absent means
        /// <see cref="AppInstallSources.Ime"/>, the channel every app link carried before channels
        /// existed. Returns <c>false</c> for an unknown value (caller should emit a 400).
        /// </summary>
        public static bool TryParseSourceQueryParam(string? raw, out string source)
        {
            source = string.IsNullOrEmpty(raw) ? AppInstallSources.Ime : raw!.Trim().ToLowerInvariant();
            return AppInstallSources.IsKnown(source);
        }

        /// <summary>The arguments the analytics and sessions routes of one app share.</summary>
        public readonly record struct AppQuery(string AppName, string? TenantId, int Days, string Source);

        /// <summary>
        /// Parses the arguments of a per-app route; <c>false</c> with the message of the 400 otherwise.
        /// <paramref name="readTenantId"/> is for the global routes only: a tenant route takes its tenant from the
        /// caller and leaves <see cref="AppQuery.TenantId"/> null.
        /// </summary>
        public static bool TryParseAppQuery(NameValueCollection query, bool readTenantId, out AppQuery parsed, out string error)
        {
            parsed = default;
            error = string.Empty;
            var appName = query["appName"];
            var tenantId = readTenantId ? query["tenantId"] : null;
            if (string.IsNullOrWhiteSpace(appName))
                error = "appName is required";
            else if (!IsValidOptionalTenantIdQueryParam(tenantId))
                error = "tenantId must be a valid GUID";
            else if (!TryParseSourceQueryParam(query["source"], out var source))
                error = $"source must be one of: {string.Join(", ", AppInstallSources.All)}";
            else
                parsed = new AppQuery(appName, tenantId, QueryParams.Int(query["days"], @default: 30, min: 1, max: 365), source);
            return error.Length == 0;
        }

        // ── Opt-in pagination ───────────────────────────────────────────────

        /// <summary>Upper bound for a single <c>apps/list</c> page when the caller opts into pagination.</summary>
        public const int MaxAppsPageSize = 1000;

        public readonly struct AppsPaging
        {
            /// <summary>Null when the caller did not pass <c>pageSize</c> (legacy full-array mode).</summary>
            public int? PageSize { get; init; }
            public int Skip { get; init; }
            public string? Error { get; init; }
        }

        /// <summary>
        /// Parses the optional <c>?pageSize=</c> / <c>?skip=</c> pagination params. Absent
        /// <c>pageSize</c> means legacy mode (return the full array). The apps list is aggregated
        /// in-memory from a deterministic sort, so a plain integer offset is a stable cursor — no
        /// HMAC continuation token is needed (unlike the Azure-Table-backed config/all surface).
        /// </summary>
        public static AppsPaging ParseAppsPaging(NameValueCollection query)
        {
            if (!QueryParams.TryInt(query["pageSize"], "pageSize", 1, MaxAppsPageSize, out var pageSize, out var error))
                return new AppsPaging { Error = error };
            if (pageSize == null)
                return new AppsPaging { PageSize = null, Skip = 0 };

            if (!QueryParams.TryInt(query["skip"], "skip", 0, int.MaxValue, out var skip, out error))
                return new AppsPaging { Error = error };

            return new AppsPaging { PageSize = pageSize, Skip = skip ?? 0 };
        }

        // ── Data loaders ────────────────────────────────────────────────────

        /// <summary>Caps concurrent session point-reads in the device-model join so a wide app doesn't fan out hundreds of simultaneous Table reads.</summary>
        private const int SessionJoinConcurrency = 10;

        /// <summary>
        /// Loads app install summaries for the given scope, scoped server-side to the last
        /// <paramref name="days"/> days via a <c>StartedAt ge</c> filter (so a days=30 view does not
        /// dematerialize the full StartedAt history). The cutoff is derived just before the in-memory
        /// cutoff the Build* methods re-apply, so the server filter is never narrower than the in-memory
        /// one — at worst it returns a few extra boundary rows that the in-memory filter trims.
        /// - tenantId != null → tenant-scoped (per-tenant endpoint or global admin viewing one tenant)
        /// - tenantId == null → all tenants (global admin aggregated view)
        /// </summary>
        public static Task<List<AppInstallSummary>> LoadSummariesAsync(
            IMetricsRepository repo, string? tenantId, int days)
        {
            var sinceUtc = DateTime.UtcNow.AddDays(-days);
            // Column-projected to what the Build* aggregations actually read — the DO telemetry
            // block on the wide row is dashboard-irrelevant transfer (see AppsDashboardProjection).
            return repo.GetAppsDashboardSummariesAsync(sinceUtc, string.IsNullOrEmpty(tenantId) ? null : tenantId);
        }

        /// <summary>
        /// Resolves the (TenantId, SessionId) → SessionSummary lookup used by the device-model join.
        /// Point-reads run with bounded concurrency (<see cref="SessionJoinConcurrency"/>) rather than the
        /// previous serial await-in-loop, which cost one sequential round-trip per distinct session.
        /// Keys with an empty tenant or session id are skipped; misses (deleted session) are simply absent.
        /// </summary>
        private static async Task<Dictionary<string, SessionSummary>> LoadSessionLookupAsync(
            ISessionRepository sessionRepo, IEnumerable<(string TenantId, string SessionId)> keys)
        {
            var distinct = keys
                .Where(k => !string.IsNullOrEmpty(k.TenantId) && !string.IsNullOrEmpty(k.SessionId))
                .Distinct()
                .ToList();

            using var gate = new SemaphoreSlim(SessionJoinConcurrency);
            var tasks = distinct.Select(async key =>
            {
                await gate.WaitAsync();
                try { return (key, sess: await sessionRepo.GetSessionAsync(key.TenantId, key.SessionId)); }
                finally { gate.Release(); }
            });

            var results = await Task.WhenAll(tasks);

            var lookup = new Dictionary<string, SessionSummary>();
            foreach (var (key, sess) in results)
                if (sess != null) lookup[$"{key.TenantId}|{key.SessionId}"] = sess;
            return lookup;
        }

        // ── /apps/list ──────────────────────────────────────────────────────

        /// <summary>
        /// Builds the list response body (everything except HTTP wrapping). When <paramref name="pageSize"/>
        /// is null the legacy full-array body is returned (the web UI paginates client-side); when set, an
        /// offset-paginated envelope is returned with <c>count</c>/<c>offset</c>/<c>pageSize</c>/<c>nextLink</c>
        /// (so an MCP caller can page a large fleet's app list). <paramref name="nextLinkForOffset"/> builds the
        /// route-specific nextLink for the next offset; it is only invoked when more pages remain.
        /// </summary>
        public static AppsListResponse BuildAppsListResponse(
            List<AppInstallSummary> allSummaries,
            int days,
            int? pageSize = null,
            int skip = 0,
            Func<int, string>? nextLinkForOffset = null)
        {
            var now = DateTime.UtcNow;
            var cutoff = now.AddDays(-days);
            var midpoint = now.AddDays(-days / 2.0);

            var summaries = allSummaries.Where(s => s.StartedAt >= cutoff).ToList();

            // F1 PR1 (audit Q3): appId-collision rows merge two distinct apps under one name —
            // they are excluded from every per-app group and disclosed via collisionExcluded.
            var collisionExcluded = summaries.Count(s => s.AppIdCollision);

            // One group per (channel, name): an Intune app and a RealmJoin package that share a
            // display name are different installs and stay separate rows.
            var apps = summaries.Where(s => !s.AppIdCollision).GroupBy(s => (Source: AppInstallSources.Normalize(s.Source), s.AppName)).Select(g =>
            {
                // PR0 classification (see MetricsMath.IsSkipTerminalState / HasMeasuredDuration):
                // skips leave the rate + durations; duration stats read measured rows only.
                var total = g.Count();
                var succeededAll = g.Where(s => s.Status == "Succeeded").ToList();
                var skipped = succeededAll.Count(MetricsMath.IsSkipTerminalState);
                var installed = succeededAll.Where(s => !MetricsMath.IsSkipTerminalState(s)).ToList();
                var measured = installed.Where(MetricsMath.HasMeasuredDuration).ToList();
                var failed = g.Count(s => s.Status == "Failed");
                var failureRate = MetricsMath.TerminalFailureRatePct(failed, installed.Count);

                var firstHalf = g.Where(s => s.StartedAt < midpoint).ToList();
                var secondHalf = g.Where(s => s.StartedAt >= midpoint).ToList();
                var (trend, trendDelta) = ComputeFailureTrend(firstHalf, secondHalf);

                return new AppsListItem
                {
                    AppName = g.Key.AppName,
                    Source = g.Key.Source,
                    AppType = g.Select(s => s.AppType).FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? string.Empty,
                    TotalInstalls = total,
                    Succeeded = installed.Count,
                    Skipped = skipped,
                    Unmeasured = installed.Count - measured.Count,
                    Failed = failed,
                    FailureRate = failureRate,
                    AvgDurationSeconds = measured.Count > 0 ? Math.Round(measured.Average(s => s.DurationSeconds), 0) : 0,
                    MaxDurationSeconds = measured.Count > 0 ? measured.Max(s => s.DurationSeconds) : 0,
                    AvgDownloadBytes = measured.Count > 0 ? (long)measured.Average(s => s.DownloadBytes) : 0,
                    Trend = trend,
                    TrendDelta = trendDelta,
                    LastSeenAt = g.Max(s => s.CompletedAt ?? s.StartedAt)
                };
            })
            .OrderByDescending(a => a.Failed)
            .ThenByDescending(a => a.FailureRate)
            .ThenBy(a => a.AppName, StringComparer.OrdinalIgnoreCase) // deterministic tiebreaker for stable paging cursors
            .ThenBy(a => a.Source, StringComparer.Ordinal)
            .ToList();

            // Legacy mode: caller did not opt into pagination → full array (web UI pages client-side).
            if (pageSize == null)
            {
                return new AppsListResponse
                {
                    Success = true,
                    TotalApps = apps.Count,
                    TotalInstalls = summaries.Count,
                    CollisionExcluded = collisionExcluded,
                    WindowDays = days,
                    Apps = apps
                };
            }

            // Opt-in pagination: offset-based slice over the deterministically sorted list.
            var offset = skip < 0 ? 0 : skip;
            var page = apps.Skip(offset).Take(pageSize.Value).ToList();
            var nextOffset = offset + page.Count;
            var hasMore = nextOffset < apps.Count;

            return new AppsListResponse
            {
                Success = true,
                TotalApps = apps.Count,
                TotalInstalls = summaries.Count,
                CollisionExcluded = collisionExcluded,
                WindowDays = days,
                Count = page.Count,
                Offset = offset,
                PageSize = pageSize.Value,
                Apps = page,
                NextLink = hasMore ? nextLinkForOffset?.Invoke(nextOffset) : null
            };
        }

        // ── /apps/analytics ─────────────────────────────────────────────────

        /// <summary>
        /// Builds the analytics response body for a single app.
        /// Loads sessions individually via the session repository for the device-model join.
        /// </summary>
        public static async Task<AppAnalyticsResponse> BuildAnalyticsResponseAsync(
            List<AppInstallSummary> allSummaries,
            ISessionRepository sessionRepo,
            string appName,
            string source,
            int days,
            IReadOnlyList<AppVersionRegressionAlert>? versionRegressions = null)
        {
            // Active duration-regression episodes for THIS app (tracker rows; models serialize
            // camelCase on the wire like the rule-stats regressions[] block).
            var appVersionRegressions = versionRegressions ?? Array.Empty<AppVersionRegressionAlert>();

            var now = DateTime.UtcNow;
            var cutoff = now.AddDays(-days);
            var midpoint = now.AddDays(-days / 2.0);

            var inWindow = allSummaries
                .Where(s => IsSameApp(s, appName, source) && s.StartedAt >= cutoff)
                .ToList();

            // F1 PR1 (audit Q3): collision rows under this name mix in a second app's outcomes —
            // excluded from every stat below, disclosed via collisionExcluded.
            var collisionExcluded = inWindow.Count(s => s.AppIdCollision);
            var summaries = inWindow.Where(s => !s.AppIdCollision).ToList();

            if (summaries.Count == 0)
            {
                return new AppAnalyticsResponse
                {
                    Success = true,
                    AppName = appName,
                    Source = source,
                    AppType = string.Empty,
                    WindowDays = days,
                    CollisionExcluded = collisionExcluded,
                    Bucket = "day",
                    Summary = new AppAnalyticsSummary
                    {
                        TotalInstalls = 0,
                        Succeeded = 0,
                        Skipped = 0,
                        Unmeasured = 0,
                        Failed = 0,
                        FailureRate = 0,
                        AvgDurationSeconds = 0,
                        P95DurationSeconds = 0,
                        AvgDownloadBytes = 0,
                        Trend = "stable",
                        TrendDelta = null,
                        FlakinessScore = 0.0
                    },
                    TimeSeries = Array.Empty<AppAnalyticsTimeBucket>(),
                    VersionBreakdown = Array.Empty<AppVersionBreakdownItem>(),
                    InstallerPhaseBreakdown = Array.Empty<AppInstallerPhaseCount>(),
                    TopFailureCodes = Array.Empty<AppAnalyticsFailureCode>(),
                    DetectionFailureCount = 0,
                    DeviceModelBreakdown = Array.Empty<AppDeviceModelBreakdownItem>(),
                    // Lockstep with the full response: episodes can outlive the window's data
                    // (e.g. a shrunk days= selection), so the block is still surfaced here.
                    VersionRegressions = appVersionRegressions
                };
            }

            var total = summaries.Count;
            // PR0 classification — skips leave rate + durations; durations read measured rows only.
            var succeededAll = summaries.Where(s => s.Status == "Succeeded").ToList();
            var skipped = succeededAll.Count(MetricsMath.IsSkipTerminalState);
            var installed = succeededAll.Where(s => !MetricsMath.IsSkipTerminalState(s)).ToList();
            var measured = installed.Where(MetricsMath.HasMeasuredDuration).ToList();
            var succeeded = installed.Count;
            var failed = summaries.Count(s => s.Status == "Failed");
            var incomplete = summaries.Count(s => s.Status == "Incomplete");
            var failureRate = MetricsMath.TerminalFailureRatePct(failed, succeeded);
            var avgDurationSeconds = measured.Count > 0 ? Math.Round(measured.Average(s => s.DurationSeconds), 0) : 0;
            var p95DurationSeconds = Percentile(measured.Select(s => s.DurationSeconds).ToList(), 0.95);
            var avgDownloadBytes = measured.Count > 0 ? (long)measured.Average(s => s.DownloadBytes) : 0;

            // Trend (same rule as list endpoint).
            var firstHalf = summaries.Where(s => s.StartedAt < midpoint).ToList();
            var secondHalf = summaries.Where(s => s.StartedAt >= midpoint).ToList();
            var (trend, trendDelta) = ComputeFailureTrend(firstHalf, secondHalf);

            var flakinessScore = total > 0
                ? Math.Round((double)summaries.Count(s => s.AttemptNumber > 1) / total, 3)
                : 0.0;

            var bucket = days <= 30 ? "day" : "week";
            var timeSeries = BuildTimeSeries(summaries, cutoff, now, bucket);

            var versionBreakdown = summaries
                .Where(s => !string.IsNullOrEmpty(s.AppVersion))
                .GroupBy(s => s.AppVersion)
                .Select(g =>
                {
                    var vTotal = g.Count();
                    var vFailed = g.Count(s => s.Status == "Failed");
                    // Same PR0 convention as the top-level rate: skips are not attempts.
                    var vSucceeded = g.Count(s => MetricsMath.IsInstalled(s));
                    // Same measured population as the top-level duration stats: succeeded,
                    // non-skip, and a plausible observed duration (0s = start unobserved,
                    // >6h = back-stamped batch — both excluded, never averaged in).
                    var vDurations = g
                        .Where(s => MetricsMath.IsInstalled(s))
                        .Where(MetricsMath.HasMeasuredDuration)
                        .Select(s => s.DurationSeconds)
                        .ToList();
                    return new AppVersionBreakdownItem
                    {
                        AppVersion = g.Key,
                        Installs = vTotal,
                        Succeeded = vSucceeded,
                        Failed = vFailed,
                        FailureRate = MetricsMath.TerminalFailureRatePct(vFailed, vSucceeded),
                        MeasuredInstalls = vDurations.Count,
                        MedianDurationSeconds = Percentile(vDurations, 0.50),
                        P95DurationSeconds = Percentile(vDurations, 0.95)
                    };
                })
                .OrderByDescending(v => v.Installs)
                .ToList();

            var installerPhaseBreakdown = summaries
                .Where(s => s.Status == "Failed" && !string.IsNullOrEmpty(s.InstallerPhase))
                .GroupBy(s => s.InstallerPhase)
                .Select(g => new AppInstallerPhaseCount { Phase = g.Key, Failed = g.Count() })
                .OrderByDescending(p => p.Failed)
                .ToList();

            var topFailureCodes = TopFailureCodes(summaries, 5);

            var detectionFailureCount = summaries.Count(s =>
                s.Status == "Failed" && Constants.AppFailureTypes.IsDetectionFailure(s.FailureCode));

            // Device-model correlation: join via session lookup.
            // Global-admin (no tenant filter) summaries may span multiple tenants, so we use
            // each summary's own TenantId for the lookup instead of a single passed-in tenantId.
            var sessionLookup = await LoadSessionLookupAsync(
                sessionRepo, summaries.Select(s => (s.TenantId, s.SessionId)));

            var deviceModelBreakdown = summaries
                .Where(s => sessionLookup.ContainsKey($"{s.TenantId}|{s.SessionId}"))
                .Select(s => new
                {
                    Summary = s,
                    Manufacturer = sessionLookup[$"{s.TenantId}|{s.SessionId}"].Manufacturer ?? "Unknown",
                    Model = sessionLookup[$"{s.TenantId}|{s.SessionId}"].Model ?? "Unknown"
                })
                .GroupBy(x => new { x.Manufacturer, x.Model })
                .Select(g => new
                {
                    g.Key,
                    Installs = g.Count(),
                    Failed = g.Count(x => x.Summary.Status == "Failed"),
                    // PR0 convention: skips are not attempts (same population as the headline rate).
                    Succeeded = g.Count(x => MetricsMath.IsInstalled(x.Summary))
                })
                // Sample floor on exactly the rate's base (failed + succeeded, no skips): a model
                // with many in-flight or skipped rows but few outcomes is still too noisy to rank.
                .Where(m => m.Failed + m.Succeeded >= 5)
                .Select(m =>
                {
                    var modelFailureRate = MetricsMath.TerminalFailureRatePct(m.Failed, m.Succeeded);
                    var lift = failureRate > 0
                        ? Math.Round(modelFailureRate / failureRate, 2)
                        : 0;
                    return new AppDeviceModelBreakdownItem
                    {
                        Manufacturer = m.Key.Manufacturer,
                        Model = m.Key.Model,
                        Installs = m.Installs,
                        Succeeded = m.Succeeded,
                        Failed = m.Failed,
                        FailureRate = modelFailureRate,
                        LiftVsBaseline = lift
                    };
                })
                .OrderByDescending(m => m.LiftVsBaseline)
                .ToList();

            var appType = summaries.Select(s => s.AppType).FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? string.Empty;

            return new AppAnalyticsResponse
            {
                Success = true,
                AppName = appName,
                Source = source,
                AppType = appType,
                WindowDays = days,
                CollisionExcluded = collisionExcluded,
                Bucket = bucket,
                Summary = new AppAnalyticsSummary
                {
                    TotalInstalls = total,
                    Succeeded = succeeded,
                    Skipped = skipped,
                    Unmeasured = installed.Count - measured.Count,
                    Failed = failed,
                    Incomplete = incomplete,
                    FailureRate = failureRate,
                    AvgDurationSeconds = avgDurationSeconds,
                    P95DurationSeconds = p95DurationSeconds,
                    AvgDownloadBytes = avgDownloadBytes,
                    Trend = trend,
                    TrendDelta = trendDelta,
                    FlakinessScore = flakinessScore
                },
                TimeSeries = timeSeries,
                VersionBreakdown = versionBreakdown,
                InstallerPhaseBreakdown = installerPhaseBreakdown,
                TopFailureCodes = topFailureCodes,
                DetectionFailureCount = detectionFailureCount,
                DeviceModelBreakdown = deviceModelBreakdown,
                VersionRegressions = appVersionRegressions
            };
        }

        /// <summary>
        /// The rows of one app: its name case-insensitively and its normalized install channel. Shared
        /// by the analytics, sessions and fleet-context views.
        /// </summary>
        internal static bool IsSameApp(AppInstallSummary s, string appName, string source)
            => string.Equals(s.AppName, appName, StringComparison.OrdinalIgnoreCase)
               && AppInstallSources.Normalize(s.Source) == source;

        /// <summary>
        /// The most frequent failure codes of the failed rows, most frequent first: the code as the row
        /// carries it (an error code, an exit code or a failure type), with the first exit code and the
        /// first message of its rows.
        /// </summary>
        internal static List<AppAnalyticsFailureCode> TopFailureCodes(IEnumerable<AppInstallSummary> rows, int take)
            => rows
                .Where(s => s.Status == "Failed" && !string.IsNullOrEmpty(s.FailureCode))
                .GroupBy(s => s.FailureCode)
                .Select(g => new AppAnalyticsFailureCode
                {
                    Code = g.Key,
                    ExitCode = g.Select(s => s.ExitCode).FirstOrDefault(e => e.HasValue),
                    Count = g.Count(),
                    SampleMessage = g.Select(s => s.FailureMessage).FirstOrDefault(m => !string.IsNullOrEmpty(m)) ?? string.Empty
                })
                .OrderByDescending(f => f.Count)
                .Take(take)
                .ToList();

        // ── /apps/fleet-context ─────────────────────────────────────────────

        /// <summary>Window of the fleet context: the week before the request.</summary>
        public const int FleetContextDays = 7;

        /// <summary>
        /// How one app fared in the tenant's other enrollments. <paramref name="appRows"/> are the app's
        /// rows (<see cref="IsSameApp"/>); one row is one enrollment, its row key starts with the session
        /// id. Left out: rows before <paramref name="cutoff"/>, the rows of
        /// <paramref name="excludeSessionId"/>, and with <paramref name="appId"/> a row carrying a
        /// different app id (another app of the same name). Collision rows are left out and counted, as
        /// in the analytics view. The outcome classes follow the analytics view.
        /// </summary>
        public static GetAppFleetContextResponse BuildFleetContextResponse(
            IEnumerable<AppInstallSummary> appRows,
            string appName,
            string source,
            string? appId,
            string? excludeSessionId,
            DateTime cutoff)
        {
            var others = appRows
                .Where(s => s.StartedAt >= cutoff)
                .Where(s => string.IsNullOrEmpty(excludeSessionId)
                            || !string.Equals(s.SessionId, excludeSessionId, StringComparison.OrdinalIgnoreCase))
                .Where(s => string.IsNullOrEmpty(appId)
                            || string.IsNullOrEmpty(s.AppId)
                            || string.Equals(s.AppId, appId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var rows = others.Where(s => !s.AppIdCollision).ToList();

            return new GetAppFleetContextResponse
            {
                Success = true,
                AppName = appName,
                Source = source,
                WindowDays = FleetContextDays,
                Installed = rows.Count(MetricsMath.IsInstalled),
                Skipped = rows.Count(s => s.Status == "Succeeded" && MetricsMath.IsSkipTerminalState(s)),
                Failed = rows.Count(s => s.Status == "Failed"),
                Incomplete = rows.Count(s => s.Status == "Incomplete"),
                InProgress = rows.Count(s => s.Status is not ("Succeeded" or "Failed" or "Incomplete")),
                CollisionExcluded = others.Count - rows.Count,
                TopFailureCodes = TopFailureCodes(rows, 3),
            };
        }

        // ── /apps/sessions ──────────────────────────────────────────────────

        public static async Task<AppSessionsResponse> BuildSessionsResponseAsync(
            List<AppInstallSummary> allSummaries,
            ISessionRepository sessionRepo,
            string appName,
            string source,
            int days,
            string statusFilter,
            string? modelFilter,
            string? versionFilter,
            int offset,
            int limit)
        {
            var cutoff = DateTime.UtcNow.AddDays(-days);

            var summaries = allSummaries
                .Where(s => IsSameApp(s, appName, source) && s.StartedAt >= cutoff)
                .ToList();

            if (statusFilter == "failed")
                summaries = summaries.Where(s => s.Status == "Failed").ToList();
            else if (statusFilter == "succeeded")
                summaries = summaries.Where(s => s.Status == "Succeeded").ToList();

            if (!string.IsNullOrWhiteSpace(versionFilter))
                summaries = summaries
                    .Where(s => string.Equals(s.AppVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            // Batch-fetch sessions for device info. Uses each summary's TenantId so global-admin
            // aggregated view works correctly across tenants.
            var sessionLookup = await LoadSessionLookupAsync(
                sessionRepo, summaries.Select(s => (s.TenantId, s.SessionId)));

            if (!string.IsNullOrWhiteSpace(modelFilter))
            {
                summaries = summaries
                    .Where(s => sessionLookup.TryGetValue($"{s.TenantId}|{s.SessionId}", out var sess)
                                && string.Equals(sess.Model, modelFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var ordered = summaries
                .OrderBy(s => s.Status == "Failed" ? 0 : s.Status == "InProgress" ? 1 : 2)
                .ThenByDescending(s => s.StartedAt)
                .ToList();

            var total = ordered.Count;
            var page = ordered.Skip(offset).Take(limit).ToList();

            var items = page.Select(s =>
            {
                sessionLookup.TryGetValue($"{s.TenantId}|{s.SessionId}", out var sess);
                return new AppSessionItem
                {
                    SessionId = s.SessionId,
                    TenantId = s.TenantId,
                    DeviceName = sess?.DeviceName ?? string.Empty,
                    Manufacturer = sess?.Manufacturer ?? string.Empty,
                    Model = sess?.Model ?? string.Empty,
                    AppVersion = s.AppVersion,
                    Status = s.Status,
                    InstallerPhase = s.InstallerPhase,
                    FailureCode = s.FailureCode,
                    ExitCode = s.ExitCode,
                    AttemptNumber = s.AttemptNumber,
                    StartedAt = s.StartedAt,
                    DurationSeconds = s.DurationSeconds,
                    // 2+ = the IME processed this app in multiple passes (device-ESP
                    // evaluation + real install) — explains a completion far after startedAt.
                    InstallPassCount = s.InstallPassCount
                };
            }).ToList();

            return new AppSessionsResponse
            {
                Success = true,
                Total = total,
                Offset = offset,
                Limit = limit,
                Items = items
            };
        }

        // ── Helpers ─────────────────────────────────────────────────────────

        /// <summary>
        /// Failure-rate trend between the two halves of the window, shared by the list and
        /// analytics endpoints. Rates follow the terminal-only convention
        /// (<see cref="MetricsMath.TerminalFailureRatePct"/>), and a non-stable trend requires
        /// at least 5 FINISHED installs in BOTH halves — too noisy otherwise, and a half made
        /// up of in-flight installs has no outcome to trend on.
        /// </summary>
        private static (string Trend, double? TrendDelta) ComputeFailureTrend(
            List<AppInstallSummary> firstHalf, List<AppInstallSummary> secondHalf)
        {
            // PR0 convention: skips are not attempts — keep the trend on the same population
            // as the headline failure rate, or a wave of not-applicable update policies would
            // fake an "improving" trend.
            var fhFailed = firstHalf.Count(s => s.Status == "Failed");
            var fhSucceeded = firstHalf.Count(s => MetricsMath.IsInstalled(s));
            var shFailed = secondHalf.Count(s => s.Status == "Failed");
            var shSucceeded = secondHalf.Count(s => MetricsMath.IsInstalled(s));
            if (fhFailed + fhSucceeded < 5 || shFailed + shSucceeded < 5)
                return ("stable", null);

            var delta = Math.Round(
                MetricsMath.TerminalFailureRatePct(shFailed, shSucceeded)
                - MetricsMath.TerminalFailureRatePct(fhFailed, fhSucceeded), 1);
            var trend = delta < -1 ? "improving" : delta > 1 ? "worsening" : "stable";
            return (trend, delta);
        }

        private static List<AppAnalyticsTimeBucket> BuildTimeSeries(List<AppInstallSummary> summaries, DateTime cutoff, DateTime now, string bucket)
        {
            var start = bucket == "week" ? StartOfWeek(cutoff) : cutoff.Date;
            var end = now.Date;

            var bucketed = new Dictionary<DateTime, List<AppInstallSummary>>();
            var cursor = start;
            while (cursor <= end)
            {
                bucketed[cursor] = new List<AppInstallSummary>();
                cursor = bucket == "week" ? cursor.AddDays(7) : cursor.AddDays(1);
            }

            foreach (var s in summaries)
            {
                var key = bucket == "week" ? StartOfWeek(s.StartedAt) : s.StartedAt.Date;
                if (bucketed.ContainsKey(key))
                    bucketed[key].Add(s);
            }

            return bucketed
                .OrderBy(kv => kv.Key)
                .Select(kv =>
                {
                    var items = kv.Value;
                    var bTotal = items.Count;
                    var bFailed = items.Count(s => s.Status == "Failed");
                    // PR0 convention: skips are not attempts; durations read measured rows only.
                    var bInstalled = items.Where(s => MetricsMath.IsInstalled(s)).ToList();
                    var bMeasured = bInstalled.Where(MetricsMath.HasMeasuredDuration).ToList();
                    return new AppAnalyticsTimeBucket
                    {
                        BucketStart = DateTime.SpecifyKind(kv.Key, DateTimeKind.Utc),
                        Installs = bTotal,
                        Succeeded = bInstalled.Count,
                        Failed = bFailed,
                        FailureRate = MetricsMath.TerminalFailureRatePct(bFailed, bInstalled.Count),
                        AvgDurationSeconds = bMeasured.Count > 0 ? Math.Round(bMeasured.Average(s => s.DurationSeconds), 0) : 0
                    };
                })
                .ToList();
        }

        private static DateTime StartOfWeek(DateTime dt)
        {
            var date = dt.Date;
            int diff = (7 + (date.DayOfWeek - DayOfWeek.Monday)) % 7;
            return date.AddDays(-diff);
        }

        // Internal so AppVersionRegressionRadar shares the same nearest-rank convention.
        // Thin delegation onto the single shared implementation (PercentileMath) — parallel
        // implementations would invite subtle median drift.
        internal static int Percentile(List<int> values, double percentile)
        {
            if (values.Count == 0) return 0;
            var sorted = values.Select(v => (double)v).OrderBy(v => v).ToList();
            return (int)Helpers.PercentileMath.Percentile(sorted, percentile);
        }
    }
}
