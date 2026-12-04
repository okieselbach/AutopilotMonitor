using System.Text.Json;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// The maintenance task <c>aiClientRefusals</c>: tells the operator about AI clients the MCP server's sign-in
    /// turned away because their callback host is on no redirect list. Such a client is one nobody has allowed yet,
    /// and its vendor or user rarely writes in; the refusal line in the MCP server's log is the only trace.
    /// <para>
    /// One fixed query over the MCP log (the last two days, reason <c>host</c> only, grouped by host), then one ops
    /// event (<see cref="OpsEventTypes.AiClientSignInRefused"/>) and one bell per host that has none in the last
    /// 30 days. The events this task wrote are its memory: there is no state of its own. More new hosts in one run
    /// than <see cref="MaxSingleEvents"/> are somebody trying addresses, not a client: they arrive as one summary
    /// event, at most once in 24 hours.
    /// </para>
    /// <para>
    /// Outcomes (D-460): no workspace configured is a skip; a query that fails or runs out of its budget and a
    /// failed read of the earlier events fail the task before anything is written; a result the store cut short and
    /// an event that could not be written make it partial. A partial or failed task stays due.
    /// </para>
    /// </summary>
    public class AiClientRefusalMaintenance
    {
        /// <summary>The refusal line of the MCP server's sign-in starts with this (its <c>type</c> key comes first).</summary>
        internal const string RefusalLinePrefix = "{\"type\":\"oauth_redirect_refused\"";

        /// <summary>The one refusal reason that means "an address on no list"; every other reason is a malformed or a known address.</summary>
        internal const string HostReason = "host";

        /// <summary>How far back a run reads. Two days cover a run that failed and the hours a workspace lags behind.</summary>
        internal static readonly TimeSpan LookBack = TimeSpan.FromDays(2);

        /// <summary>One event per host in this time.</summary>
        internal static readonly TimeSpan QuietPerHost = TimeSpan.FromDays(30);

        /// <summary>One summary event in this time.</summary>
        internal static readonly TimeSpan QuietPerSummary = TimeSpan.FromHours(24);

        /// <summary>Up to this many new hosts in one run get an event each; more arrive as one summary.</summary>
        internal const int MaxSingleEvents = 5;

        /// <summary>The hosts a run reads, the ones with the most attempts first.</summary>
        internal const int MaxHostsRead = 50;

        internal const int MaxSummaryHosts = 10;
        internal const int MaxClientNames = 5;
        internal const int MaxNameLength = 100;
        internal const int MaxPaths = 3;
        internal const int MaxPathLength = 200;
        internal const int MaxStages = 4;
        internal const int MaxStageLength = 20;

        public const string BellType = "ai_client_refused";

        private const int QueryBudgetSeconds = 60;

        // The shape the MCP server names a host in (PLAIN_HOST in oauth.ts): a hostname or an address literal.
        private static readonly Regex PlainHost = new Regex(
            @"^(?:[a-z0-9._-]{1,253}|\[[0-9a-f:.]{2,45}\])$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        private static readonly string[] ReservedDomains = { "example.com", "example.net", "example.org" };
        private static readonly string[] ReservedTopLevels = { "example", "test", "invalid", "localhost" };

        private readonly LogQuerySourceCatalog _sources;
        private readonly LogQueryExecutor _executor;
        private readonly IOpsEventRepository _opsEventRepo;
        private readonly OpsEventService _opsEvents;
        private readonly GlobalNotificationService _bell;
        private readonly ILogger<AiClientRefusalMaintenance> _logger;
        private readonly TimeProvider _time;

        public AiClientRefusalMaintenance(
            LogQuerySourceCatalog sources,
            LogQueryExecutor executor,
            IOpsEventRepository opsEventRepo,
            OpsEventService opsEvents,
            GlobalNotificationService bell,
            ILogger<AiClientRefusalMaintenance> logger)
            : this(sources, executor, opsEventRepo, opsEvents, bell, logger, TimeProvider.System)
        {
        }

        internal AiClientRefusalMaintenance(
            LogQuerySourceCatalog sources,
            LogQueryExecutor executor,
            IOpsEventRepository opsEventRepo,
            OpsEventService opsEvents,
            GlobalNotificationService bell,
            ILogger<AiClientRefusalMaintenance> logger,
            TimeProvider time)
        {
            _sources = sources;
            _executor = executor;
            _opsEventRepo = opsEventRepo;
            _opsEvents = opsEvents;
            _bell = bell;
            _logger = logger;
            _time = time;
        }

        /// <summary>One refused callback host of the look-back window, as the query groups it.</summary>
        internal sealed record RefusedHost(
            string Host, long Attempts, DateTime FirstSeenUtc, DateTime LastSeenUtc,
            IReadOnlyList<string> Paths, IReadOnlyList<string> Stages, IReadOnlyList<string> ClientNamesAsSent);

        /// <summary>
        /// The refused hosts of [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), the ones tried most often first,
        /// one more than a run reads so it can tell that there were more. The line is matched by its start, never by
        /// <c>has</c>: a query text that names the line shows up inside other log lines. The order is a <c>sort</c>
        /// and the limit a <c>take</c>: <c>top</c> takes one sort expression, a second one is a syntax error.
        /// </summary>
        internal static string Query(DateTime fromUtc, DateTime toUtc) => $$"""
            ContainerAppConsoleLogs_CL
            | where TimeGenerated >= {{KqlRows.Literal(fromUtc)}} and TimeGenerated < {{KqlRows.Literal(toUtc)}}
            | where Log_s startswith '{{RefusalLinePrefix}}'
            | extend d = parse_json(Log_s)
            | where tostring(d.reason) == '{{HostReason}}'
            | extend host = tolower(tostring(d.host))
            | where isnotempty(host)
            | summarize attempts = count(), firstSeen = min(TimeGenerated), lastSeen = max(TimeGenerated), paths = make_set(tostring(d.path), {{MaxPaths}}), stages = make_set(tostring(d.stage), {{MaxStages}}), clients = make_set(tostring(d.client), {{MaxClientNames}}) by host
            | sort by attempts desc, lastSeen desc
            | take {{MaxHostsRead + 1}}
            """;

        internal static List<RefusedHost> Parse(KqlTable table) => KqlRows.Read(table, r => new RefusedHost(
            r.Str("host"), r.Long("attempts"), r.Date("firstSeen") ?? DateTime.MinValue, r.Date("lastSeen") ?? DateTime.MinValue,
            Cut(r.Strings("paths"), MaxPaths, MaxPathLength), Cut(r.Strings("stages"), MaxStages, MaxStageLength),
            Cut(r.Strings("clients"), MaxClientNames, MaxNameLength)));

        /// <summary>
        /// The first <paramref name="count"/> values, each cut to <paramref name="length"/> characters and then until
        /// its JSON form has at most twice that many. The size of an event is bounded here and not by what the log
        /// happens to hold: the serializer writes every character outside plain ASCII as six, the table keeps 4,096
        /// characters of the details, and an event cut there no longer parses, so its host would be told again on
        /// every run. A cut never ends inside a surrogate pair.
        /// </summary>
        internal static List<string> Cut(IEnumerable<string> values, int count, int length) => values.Take(count)
            .Select(value =>
            {
                var cut = value.Length > length ? value[..length] : value;
                while (cut.Length > 0 && (char.IsHighSurrogate(cut[^1]) || JsonSerializer.Serialize(cut).Length > 2 * length + 2))
                    cut = cut[..^1];
                return cut;
            })
            .Where(value => value.Length > 0)
            .ToList();

        /// <summary>Names reserved for documentation and tests (RFC 2606, RFC 6761): nobody runs an AI client there.</summary>
        internal static bool IsReservedTestHost(string host)
            => ReservedDomains.Any(domain => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal))
               || ReservedTopLevels.Any(top => host == top || host.EndsWith("." + top, StringComparison.Ordinal));

        public async Task RunAsync(MaintenanceTaskReporter report)
        {
            if (!_sources.TryResolve(LogQuerySources.Mcp, out var source, out var unavailable))
            {
                _logger.LogInformation("AI client refusal check skipped: {Reason}", unavailable);
                report.Skip($"{LogQuerySourceCatalog.McpWorkspaceIdSetting} not configured");
                return;
            }

            var now = _time.GetUtcNow().UtcDateTime;
            // The API's own timespan only has to cover the window; the where clause bounds it exactly.
            var timespan = $"P{(int)Math.Ceiling(LookBack.TotalDays) + 1}D";
            // A budget that runs out and a credential error throw from here: the task fails and stays due.
            var outcome = await _executor.ExecuteAsync(source!, Query(now - LookBack, now), timespan, QueryBudgetSeconds).ConfigureAwait(false);
            if (!outcome.Succeeded || outcome.Tables!.Count == 0)
            {
                var (message, code) = LogQueryExecutor.ExtractError(outcome.UpstreamBody ?? string.Empty);
                throw new InvalidOperationException($"MCP log query failed: {(int?)outcome.UpstreamStatus} {code} {message}".TrimEnd());
            }
            if (outcome.PartialReason != null)
            {
                // What came back is still true; the hosts that are missing keep the task due.
                _logger.LogWarning("AI client refusal check: the log query was cut short: {Reason}", outcome.PartialReason);
                report.Fail($"log query cut short: {outcome.PartialReason}");
            }

            var read = Parse(outcome.Tables[0]);
            var more = read.Count > MaxHostsRead;
            var refused = read.Take(MaxHostsRead)
                .Where(r => PlainHost.IsMatch(r.Host) && !IsReservedTestHost(r.Host))
                .ToList();
            report.Count("hosts refused", refused.Count);
            if (more)
                _logger.LogWarning("AI client refusal check: more than {Limit} refused hosts in the log, the rest was not read", MaxHostsRead);
            if (refused.Count == 0)
                return;

            // Fail-loud read: without the events already written nothing new may be written.
            var earlier = await _opsEventRepo.GetOpsEventsAsync(
                OpsEventCategory.Platform, now - QuietPerHost, null,
                new OpsEventQueryFilters { EventType = OpsEventTypes.AiClientSignInRefused }).ConfigureAwait(false);
            var told = earlier.Select(e => (e.Timestamp, Subject: SubjectOf(e.Details))).ToList();
            var toldHosts = told.Where(t => t.Subject.Host != null).Select(t => t.Subject.Host!).ToHashSet(StringComparer.Ordinal);

            var fresh = refused.Where(r => !toldHosts.Contains(r.Host)).ToList();
            report.Count("new", fresh.Count);
            if (fresh.Count == 0)
                return;

            if (fresh.Count > MaxSingleEvents)
            {
                if (told.Any(t => t.Subject.IsSummary && now - t.Timestamp < QuietPerSummary))
                {
                    report.Count("held back by the daily summary", fresh.Count);
                    return;
                }
                var summaryId = await _opsEvents.RecordAiClientSignInsRefusedAsync(
                    fresh.Count, more, fresh.Take(MaxSummaryHosts).Select(r => r.Host).ToList()).ConfigureAwait(false);
                if (summaryId == null)
                {
                    report.Fail("summary event not written");
                    return;
                }
                await _bell.CreateNotificationAsync(
                    BellType, "AI clients refused", $"{fresh.Count}{(more ? " or more" : string.Empty)} new callback hosts",
                    Constants.PortalOpsEventPath(summaryId)).ConfigureAwait(false);
                report.Count("summaries", 1);
                return;
            }

            var written = 0;
            foreach (var host in fresh)
            {
                var id = await _opsEvents.RecordAiClientSignInRefusedAsync(
                    host.Host, host.Paths, host.Stages, host.Attempts, host.FirstSeenUtc, host.LastSeenUtc, host.ClientNamesAsSent).ConfigureAwait(false);
                if (id == null)
                {
                    // The host has no event, so the next run finds it new again.
                    report.Fail($"event for {host.Host} not written");
                    continue;
                }
                await _bell.CreateNotificationAsync(
                    BellType, "AI client refused", $"{host.Host} · {host.Attempts} attempt{(host.Attempts == 1 ? string.Empty : "s")}",
                    Constants.PortalOpsEventPath(id)).ConfigureAwait(false);
                written++;
            }
            report.Count("events", written);
        }

        /// <summary>
        /// What an earlier event of this task was about: one host, or a summary. Details that do not parse (the table
        /// cuts them at 4,096 characters, which this task's events stay far below) are neither.
        /// </summary>
        internal static (string? Host, bool IsSummary) SubjectOf(string? detailsJson)
        {
            if (string.IsNullOrEmpty(detailsJson)) return (null, false);
            try
            {
                using var doc = JsonDocument.Parse(detailsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, false);
                if (doc.RootElement.TryGetProperty("host", out var host) && host.ValueKind == JsonValueKind.String)
                    return (host.GetString(), false);
                return (null, doc.RootElement.TryGetProperty("hostCount", out _));
            }
            catch (JsonException)
            {
                return (null, false);
            }
        }
    }
}
