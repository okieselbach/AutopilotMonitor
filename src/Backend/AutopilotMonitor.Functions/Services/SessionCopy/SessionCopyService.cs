using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>The answer of one copy call: a response body, or an error with its status.</summary>
    public sealed class SessionCopyResult
    {
        public HttpStatusCode Status { get; private init; } = HttpStatusCode.OK;
        public string? ErrorCode { get; private init; }
        public string? Error { get; private init; }
        public string? Hint { get; private init; }
        public SessionCopyResponse? Response { get; private init; }

        public static SessionCopyResult Ok(SessionCopyResponse response) => new() { Response = response };

        public static SessionCopyResult Fail(HttpStatusCode status, string code, string error, string? hint = null)
            => new() { Status = status, ErrorCode = code, Error = error, Hint = hint };
    }

    /// <summary>
    /// Copies one session into a tenant under a new session id, for demos. A call without a plan token is a dry run:
    /// it writes nothing and answers with the plan, and with a token only when the plan is clean. The same body plus
    /// that token writes the copy, provided nothing the copy would write has changed since. Global Admins only.
    /// </summary>
    public sealed class SessionCopyService
    {
        /// <summary>The audit action of a written copy, in the global audit partition.</summary>
        public const string AuditAction = "session_copied";

        /// <summary>The start of the provenance note in the Global Admin lane of every copy.</summary>
        public const string ProvenancePrefix = "copy:";

        /// <summary>Author of the copy's notes; the Global Admin who copied stands in the audit entry.</summary>
        internal const string NoteAuthor = "session-copy";
        internal const string NoteAuthorName = "Session copy";

        internal const int MaxReplacements = 500;
        internal const int MaxReplacementChars = 512;
        internal const int MinReplacementFromChars = 3;
        internal const int MaxNamePool = 500;
        internal const int MaxShiftDays = 3650;
        private const int InventoryReadParallelism = 16;

        // Statuses whose session still moves: a sweep would reclassify the copy (Stalled → Failed,
        // AwaitingUser → Incomplete) and could notify in the target tenant.
        private static readonly HashSet<string> OpenStatuses = new(StringComparer.OrdinalIgnoreCase)
        {
            nameof(SessionStatus.InProgress), nameof(SessionStatus.Pending), nameof(SessionStatus.Stalled), nameof(SessionStatus.AwaitingUser),
        };

        private static readonly Regex PoolName = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{1,63}$", RegexOptions.CultureInvariant);
        private static readonly Regex PlanTokenShape = new(@"^v1\.([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.([0-9a-f]{64})$", RegexOptions.CultureInvariant);

        // Response caps per list; the answer names what it left out.
        private const int MaxListedReplacements = 300;
        private const int MaxListedUnresolved = 100;
        private const int MaxListedLeaks = 50;
        private const int MaxListedBlockers = 50;
        private const int MaxListedEventSources = 100;
        private const int MaxListedAppNames = 300;
        private const int MaxListedSoftwareNames = 400;
        private const int MaxListedSampleMessages = 200;
        private const int MaxSourceNoteChars = 500;

        private readonly DeletionManifestBuilder _manifests;
        private readonly ISessionDeletionInventoryReader _reader;
        private readonly ISessionCopyStore _store;
        private readonly IConfigRepository _configs;
        private readonly ISessionRepository _sessions;
        private readonly IMaintenanceRepository _audit;
        private readonly ILogger<SessionCopyService> _logger;
        private readonly Func<DateTime> _clock;

        public SessionCopyService(
            DeletionManifestBuilder manifests,
            ISessionDeletionInventoryReader reader,
            ISessionCopyStore store,
            IConfigRepository configs,
            ISessionRepository sessions,
            IMaintenanceRepository audit,
            ILogger<SessionCopyService> logger)
            : this(manifests, reader, store, configs, sessions, audit, logger, () => DateTime.UtcNow)
        {
        }

        /// <summary>Test seam: injectable clock.</summary>
        internal SessionCopyService(
            DeletionManifestBuilder manifests,
            ISessionDeletionInventoryReader reader,
            ISessionCopyStore store,
            IConfigRepository configs,
            ISessionRepository sessions,
            IMaintenanceRepository audit,
            ILogger<SessionCopyService> logger,
            Func<DateTime> clock)
        {
            _manifests = manifests;
            _reader = reader;
            _store = store;
            _configs = configs;
            _sessions = sessions;
            _audit = audit;
            _logger = logger;
            _clock = clock;
        }

        public async Task<SessionCopyResult> CopyAsync(string sessionId, SessionCopyRequest body, string actor, CancellationToken ct)
        {
            var watch = Stopwatch.StartNew();
            var invalid = Validate(sessionId, body);
            if (invalid != null)
                return Fail(HttpStatusCode.BadRequest, Constants.ApiErrorCodes.BadRequest, invalid);

            var sourceSession = sessionId.Trim().ToLowerInvariant();
            var target = body.TargetTenantId!.Trim().ToLowerInvariant();
            var source = body.SourceTenantId?.Trim().ToLowerInvariant()
                         ?? (await _sessions.ResolveSessionTenantIdAsync(sourceSession).ConfigureAwait(false))?.ToLowerInvariant();
            if (string.IsNullOrEmpty(source))
            {
                return Fail(HttpStatusCode.NotFound, Constants.ApiErrorCodes.NotFound,
                    $"Session {sourceSession} was not found.",
                    "For a session the tenant lookup does not know, pass sourceTenantId.");
            }

            var replacements = (body.Replacements ?? new List<SessionCopyReplacement>())
                .Select(r => new SessionCopyReplacement { From = r.From, To = r.To })
                .ToList();
            var reserved = replacements.FirstOrDefault(r => new[] { source, sourceSession, target }
                .Any(id => string.Equals(r.From, id, StringComparison.OrdinalIgnoreCase)));
            if (reserved != null)
            {
                return Fail(HttpStatusCode.BadRequest, Constants.ApiErrorCodes.BadRequest,
                    $"replacements must not name the tenant or session ids ({reserved.From}); the copy replaces them itself.");
            }

            var sameTenant = source == target;
            if (body.Scrub == false && !sameTenant)
            {
                return Fail(HttpStatusCode.BadRequest, Constants.ApiErrorCodes.BadRequest,
                    "A copy into another tenant always replaces identities; scrub cannot be false there.");
            }
            var scrub = body.Scrub ?? !sameTenant;

            var sourceConfig = await _configs.GetTenantConfigurationAsync(source).ConfigureAwait(false);
            if (sourceConfig?.DetectionImprovementOptOut == true)
            {
                return Fail(HttpStatusCode.UnprocessableEntity, Constants.ApiErrorCodes.UnprocessableEntity,
                    "The source tenant withdrew detection-improvement analysis; its sessions are never copied.");
            }
            var targetConfig = await _configs.GetTenantConfigurationAsync(target).ConfigureAwait(false);
            if (targetConfig == null)
            {
                return Fail(HttpStatusCode.NotFound, Constants.ApiErrorCodes.NotFound,
                    $"Target tenant {target} is not known to the platform.", "Check targetTenantId.");
            }

            var sessionRow = await _reader.GetSessionRowAsync(source, sourceSession, ct).ConfigureAwait(false);
            if (sessionRow == null)
            {
                return Fail(HttpStatusCode.NotFound, Constants.ApiErrorCodes.NotFound,
                    $"Session {sourceSession} was not found in tenant {source}.");
            }
            if (SessionDeletionState.IsLocked(sessionRow.GetString("DeletionState")))
            {
                return Fail(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                    $"Session {sourceSession} is being deleted.");
            }
            var status = sessionRow.GetString("Status") ?? string.Empty;
            if (OpenStatuses.Contains(status))
            {
                return Fail(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                    $"Session {sourceSession} is still {status}; only finished sessions are copied.",
                    "Copy it once it has finished.");
            }

            string newSessionId;
            string? tokenFingerprint = null;
            if (body.PlanToken != null)
            {
                var token = PlanTokenShape.Match(body.PlanToken);
                newSessionId = token.Groups[1].Value;
                tokenFingerprint = token.Groups[2].Value;

                if (await _reader.GetSessionRowAsync(target, newSessionId, ct).ConfigureAwait(false) != null)
                {
                    return SessionCopyResult.Ok(new SessionCopyResponse
                    {
                        Outcome = SessionCopyOutcomes.AlreadyCopied,
                        Message = $"This plan token was copied already as session {newSessionId} in tenant {target}; nothing was written.",
                        NewSessionId = newSessionId,
                        SourceTenantId = source,
                        SourceSessionId = sourceSession,
                        TargetTenantId = target,
                        TargetDomain = targetConfig.DomainName,
                        Scrub = scrub,
                        DurationMs = watch.ElapsedMilliseconds,
                    });
                }
                if (await _reader.GetEntityOrNullAsync(Constants.TableNames.EventSessionIndex, target, newSessionId, ct).ConfigureAwait(false) != null)
                {
                    return Fail(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                        "A copy with this plan token is running or was interrupted.",
                        "Wait a minute and send it again; if it stays, run a new dry run (an interrupted copy is removed by the orphan sweep).");
                }
                if (await _reader.GetActiveSessionTombstoneAsync(target, newSessionId, ct).ConfigureAwait(false) != null)
                {
                    return Fail(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                        "The copy of this plan token was deleted.", "Run a new dry run for a new copy.");
                }
            }
            else
            {
                newSessionId = Guid.NewGuid().ToString("D");
            }

            var actorRecord = new DeletionActor { Type = "admin", Actor = actor };
            var manifest = await _manifests.BuildAsync(source, sourceSession, "session copy", actorRecord, new DeletionRetentionContext(), ct)
                .ConfigureAwait(false);
            var copySource = SessionCopySource.FromManifest(manifest);
            await LoadInventoryRowsAsync(copySource, ct).ConfigureAwait(false);

            int days;
            if (body.StartDate != null)
            {
                var startedAt = copySource.SessionRow != null
                                && copySource.SessionRow.Values.TryGetValue("StartedAt", out var started)
                                && started is DateTime time
                    ? DateTime.SpecifyKind(time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time, DateTimeKind.Utc)
                    : (DateTime?)null;
                if (startedAt == null)
                {
                    return Fail(HttpStatusCode.BadRequest, Constants.ApiErrorCodes.BadRequest,
                        "The session has no start time to move; use timeShiftDays.");
                }
                var startDate = DateTime.ParseExact(body.StartDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
                days = (int)(startDate.Date - startedAt.Value.Date).TotalDays;
                if (Math.Abs(days) > MaxShiftDays)
                {
                    return Fail(HttpStatusCode.BadRequest, Constants.ApiErrorCodes.BadRequest,
                        $"startDate moves the session by {days} days; at most {MaxShiftDays} are allowed.");
                }
            }
            else
            {
                days = body.TimeShiftDays ?? 0;
            }

            var plan = SessionCopyPlanner.Build(new SessionCopyPlanInput
            {
                Source = copySource,
                TargetTenantId = target,
                SourceDomain = sourceConfig?.DomainName,
                TargetDomain = targetConfig.DomainName,
                SourceOrganizationName = sourceConfig?.CompanyName,
                TargetOrganizationName = targetConfig.CompanyName,
                NewSessionId = newSessionId,
                Scrub = scrub,
                TimeShiftDays = days,
                AllowFuture = body.AllowFuture == true,
                Geo = body.Geo,
                Note = body.Note,
                Replacements = replacements,
                NamePool = body.NamePool is { Count: > 0 } pool ? pool : SessionIdentityScanner.BuiltInNamePool,
                NowUtc = _clock(),
            });

            var response = Report(plan, source, sourceSession, target, targetConfig.DomainName, scrub, days);
            if (tokenFingerprint == null)
            {
                response.Outcome = plan.IsClean ? SessionCopyOutcomes.Planned : SessionCopyOutcomes.Blocked;
                response.PlanToken = plan.IsClean ? "v1." + newSessionId + "." + plan.Fingerprint : null;
                response.Message = plan.IsClean
                    ? $"Dry run: nothing was written. The copy would write {plan.RowsByTable().Values.Sum()} rows into tenant {target} ({targetConfig.DomainName}) as session {newSessionId}. Send the same body with planToken to write it."
                    : $"Dry run: the copy cannot be written yet ({plan.Unresolved.Count} unresolved, {plan.Leaks.Count} leaks, {plan.Blockers.Count} blockers). Add replacements for the unresolved values and the leaks, then run the dry run again.";
                response.DurationMs = watch.ElapsedMilliseconds;
                return SessionCopyResult.Ok(response);
            }

            if (!string.Equals(tokenFingerprint, plan.Fingerprint, StringComparison.Ordinal) || !plan.IsClean)
            {
                return Fail(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict,
                    "The plan token does not match: the source session or the request changed since the dry run.",
                    "Run the dry run again with this body and use its new plan token.");
            }

            var now = _clock();
            var annotations = Annotations(plan, source, sourceSession, target, scrub, days, now);
            try
            {
                await new SessionCopyWriter(_store, _logger).WriteAsync(plan, target, annotations, ct).ConfigureAwait(false);
            }
            catch (SessionCopyConflictException ex)
            {
                return Fail(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, ex.Message,
                    "Wait a minute and send it again; if it stays, run a new dry run.");
            }
            catch (SessionCopyWriteException ex)
            {
                _logger.LogError(ex.InnerException,
                    "SessionCopy: writing {SourceTenantId}/{SourceSessionId} into {TargetTenantId}/{NewSessionId} failed; rolledBack={RolledBack}",
                    source, sourceSession, target, newSessionId, ex.RolledBack);
                return Fail(HttpStatusCode.InternalServerError, Constants.ApiErrorCodes.InternalError, ex.Message,
                    ex.RolledBack ? "Run the dry run again; a new plan token copies under a new session id." : null);
            }

            response.Verification = await VerifyAsync(plan, target, actorRecord).ConfigureAwait(false);
            response.Outcome = SessionCopyOutcomes.Copied;
            response.PlanToken = null;
            response.Message = response.Verification.Ok
                ? $"Copied as session {newSessionId} in tenant {target} ({targetConfig.DomainName}); the read-back found every row."
                : $"Copied as session {newSessionId} in tenant {target} ({targetConfig.DomainName}), but the read-back found problems; see verification.";
            response.DurationMs = watch.ElapsedMilliseconds;

            await _audit.LogAuditEntryAsync(
                Constants.AuditGlobalTenantId,
                action: AuditAction,
                entityType: "Session",
                entityId: newSessionId,
                performedBy: actor,
                details: new Dictionary<string, string>
                {
                    ["sourceTenantId"] = source,
                    ["sourceSessionId"] = sourceSession,
                    ["targetTenantId"] = target,
                    ["newSessionId"] = newSessionId,
                    ["scrub"] = scrub ? "on" : "off",
                    ["timeShiftDays"] = days.ToString(CultureInfo.InvariantCulture),
                    ["rows"] = plan.RowsByTable().Values.Sum().ToString(CultureInfo.InvariantCulture),
                    ["inventoryCounters"] = plan.Counters.Count.ToString(CultureInfo.InvariantCulture),
                    ["replacements"] = plan.Replacements.Count.ToString(CultureInfo.InvariantCulture),
                    ["verified"] = response.Verification.Ok ? "true" : "false",
                    ["durationMs"] = response.DurationMs.ToString(CultureInfo.InvariantCulture),
                }).ConfigureAwait(false);
            if (!response.Verification.Ok)
            {
                _logger.LogWarning("SessionCopy: read-back of {TargetTenantId}/{NewSessionId} found problems: {Problems}",
                    target, newSessionId, string.Join("; ", response.Verification.Problems));
            }
            return SessionCopyResult.Ok(response);
        }

        /// <summary>The first problem of the request body, or null; checks only what needs no storage read.</summary>
        internal static string? Validate(string sessionId, SessionCopyRequest body)
        {
            if (!Guid.TryParse(sessionId, out _))
                return "sessionId must be a GUID.";
            if (string.IsNullOrWhiteSpace(body.TargetTenantId) || !Guid.TryParse(body.TargetTenantId, out _))
                return "targetTenantId is required and must be a GUID.";
            if (body.SourceTenantId != null && !Guid.TryParse(body.SourceTenantId, out _))
                return "sourceTenantId must be a GUID.";
            if (body.TimeShiftDays != null && body.StartDate != null)
                return "Pass timeShiftDays or startDate, not both.";
            if (body.TimeShiftDays is { } shift && Math.Abs(shift) > MaxShiftDays)
                return $"timeShiftDays must be between -{MaxShiftDays} and {MaxShiftDays}.";
            if (body.StartDate != null && !DateTime.TryParseExact(body.StartDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return "startDate must be a date in the form yyyy-MM-dd.";
            if (body.PlanToken != null && !PlanTokenShape.IsMatch(body.PlanToken))
                return "planToken is not a plan token of a dry run.";
            if (body.Note != null && body.Note.Trim().Length > SessionAnnotation.MaxNoteLength)
                return $"note is longer than {SessionAnnotation.MaxNoteLength} characters.";

            var replacements = body.Replacements ?? new List<SessionCopyReplacement>();
            if (replacements.Count > MaxReplacements)
                return $"At most {MaxReplacements} replacements are allowed.";
            var froms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in replacements)
            {
                if (r == null || string.IsNullOrWhiteSpace(r.From) || r.From.Trim().Length < MinReplacementFromChars)
                    return $"Every replacement needs a 'from' of at least {MinReplacementFromChars} characters.";
                if (r.From.Length > MaxReplacementChars || (r.To ?? string.Empty).Length > MaxReplacementChars)
                    return $"A replacement value is longer than {MaxReplacementChars} characters ({Shorten(r.From)}).";
                if (r.To == null)
                    return $"The replacement of '{Shorten(r.From)}' has no 'to'.";
                if (r.From.Any(char.IsControl) || r.To.Any(char.IsControl))
                    return $"The replacement of '{Shorten(r.From)}' contains a control character.";
                if (!froms.Add(r.From))
                    return $"'{Shorten(r.From)}' is replaced twice.";
            }

            if (body.NamePool != null)
            {
                if (body.NamePool.Count == 0 || body.NamePool.Count > MaxNamePool)
                    return $"namePool needs between 1 and {MaxNamePool} names.";
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in body.NamePool)
                {
                    if (name == null || !PoolName.IsMatch(name))
                        return $"'{Shorten(name ?? string.Empty)}' is no name for the pool: 2 to 64 letters, digits, dots, hyphens or underscores, starting with a letter or digit.";
                    if (!names.Add(name))
                        return $"'{name}' is in namePool twice.";
                }
            }

            if (body.Geo is { } geo)
            {
                if (string.IsNullOrWhiteSpace(geo.City) || string.IsNullOrWhiteSpace(geo.Region)
                    || geo.City.Length > 100 || geo.Region.Length > 100)
                    return "geo needs a city and a region of at most 100 characters.";
                if (geo.Country == null || geo.Country.Length != 2 || !geo.Country.All(char.IsAsciiLetter))
                    return "geo.country must be a two-letter country code.";
                if (double.IsNaN(geo.Latitude) || geo.Latitude < -90 || geo.Latitude > 90
                    || double.IsNaN(geo.Longitude) || geo.Longitude < -180 || geo.Longitude > 180)
                    return "geo needs a latitude between -90 and 90 and a longitude between -180 and 180.";
            }
            return null;
        }

        private static string Shorten(string value) => value.Length > 40 ? value.Substring(0, 40) + "…" : value;

        private async Task LoadInventoryRowsAsync(SessionCopySource source, CancellationToken ct)
        {
            using var slots = new SemaphoreSlim(InventoryReadParallelism);
            var rows = await Task.WhenAll(source.InventoryKeys.Select(async key =>
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var row = await _store.GetSoftwareInventoryRowAsync(source.TenantId, key.Vendor ?? string.Empty, key.Name ?? string.Empty, key.Version ?? string.Empty, ct)
                        .ConfigureAwait(false);
                    return (Key: TableStorageService.BuildSoftwareInventoryRowKey(key.Vendor ?? string.Empty, key.Name ?? string.Empty, key.Version ?? string.Empty), Row: row);
                }
                finally
                {
                    slots.Release();
                }
            })).ConfigureAwait(false);
            foreach (var (key, row) in rows)
            {
                if (row != null)
                    source.InventoryRows[key] = row;
            }
        }

        private static List<TableEntity> Annotations(
            SessionCopyPlan plan, string source, string sourceSession, string target, bool scrub, int days, DateTime now)
        {
            var provenance = $"{ProvenancePrefix} source={source}/{sourceSession} at={now.ToString("o", CultureInfo.InvariantCulture)} scrub={(scrub ? "on" : "off")}"
                             + (days != 0 ? $" shift={days.ToString("+0;-0", CultureInfo.InvariantCulture)}d" : string.Empty);
            var notes = new List<(string Lane, string Note)> { (AnnotationLanes.GlobalAdmin, provenance) };
            if (!string.IsNullOrEmpty(plan.Note))
                notes.Add((AnnotationLanes.Operator, plan.Note!));
            return notes.Select(n => TableSessionAnnotationRepository.StoreAnnotation(new SessionAnnotation
            {
                TenantId = target,
                SessionId = plan.NewSessionId,
                Lane = n.Lane,
                Note = n.Note,
                AuthorUpn = NoteAuthor,
                AuthorDisplayName = NoteAuthorName,
                CreatedByUpn = NoteAuthor,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            })).ToList();
        }

        /// <summary>
        /// Reads the new session back the way its deletion would: the same rows per table, the counters in its
        /// contributions row, no source value. A problem is reported, never repaired here.
        /// </summary>
        private async Task<SessionCopyVerification> VerifyAsync(SessionCopyPlan plan, string target, DeletionActor actor)
        {
            var verification = new SessionCopyVerification();
            try
            {
                var manifest = await _manifests.BuildAsync(target, plan.NewSessionId, "session copy read-back", actor,
                    new DeletionRetentionContext(), CancellationToken.None).ConfigureAwait(false);
                foreach (var step in manifest.Steps.Where(s => s.Class != DeletionStepClass.Aggregate))
                {
                    foreach (var row in step.Rows)
                    {
                        var table = step.Table ?? DeletionTombstoneTables.Resolve(row);
                        verification.RowsByTable[table] = verification.RowsByTable.GetValueOrDefault(table) + 1;
                    }
                }
                foreach (var (table, expected) in plan.RowsByTable().OrderBy(t => t.Key, StringComparer.Ordinal))
                {
                    var found = verification.RowsByTable.GetValueOrDefault(table);
                    if (found != expected)
                        verification.Problems.Add($"{table}: {found} of {expected} rows found");
                }
                var decrements = manifest.Steps.Where(s => s.Class == DeletionStepClass.Aggregate).Sum(s => s.Decrements?.Count ?? 0);
                if (decrements != plan.Counters.Count)
                    verification.Problems.Add($"software inventory: the contributions row names {decrements} of {plan.Counters.Count} counters");

                var copied = SessionCopySource.FromManifest(manifest);
                var session = copied.SessionRow;
                var index = copied.Rows.FirstOrDefault(r => r.Table == Constants.TableNames.SessionsIndex);
                if (session != null && index != null && !string.Equals(session.GetString("IndexRowKey"), index.RowKey, StringComparison.Ordinal))
                    verification.Problems.Add("Sessions.IndexRowKey does not point to the SessionsIndex row");

                var scanner = new SessionCopyLeakScanner(plan.Replacements
                    .Select(r => r.From)
                    .Where(from => !string.Equals(from, target, StringComparison.OrdinalIgnoreCase)));
                foreach (var row in copied.Rows)
                {
                    var texts = row.Values
                        .Where(v => !SessionCopyTables.IsEncodedColumn(row.Table, v.Key))
                        .Select(v => v.Value)
                        .OfType<string>()
                        .Prepend(row.RowKey)
                        .Prepend(row.PartitionKey);
                    foreach (var text in texts)
                    {
                        var leak = scanner.Find(text).FirstOrDefault();
                        if (leak != null)
                        {
                            verification.Problems.Add($"{row.Table} {row.RowKey}: source value '{leak.Value}' found");
                            break;
                        }
                    }
                    if (verification.Problems.Count >= MaxListedLeaks)
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SessionCopy: read-back of {TargetTenantId}/{NewSessionId} failed", target, plan.NewSessionId);
                verification.Problems.Add("The read-back failed: " + ex.Message);
            }
            verification.Ok = verification.Problems.Count == 0;
            return verification;
        }

        private static SessionCopyResponse Report(
            SessionCopyPlan plan, string source, string sourceSession, string target, string? targetDomain, bool scrub, int days)
        {
            var omitted = new Dictionary<string, int>(StringComparer.Ordinal);
            List<T> Cap<T>(string name, IReadOnlyCollection<T> items, int max)
            {
                if (items.Count > max)
                    omitted[name] = items.Count - max;
                return items.Take(max).ToList();
            }

            var free = plan.FreeStrings;
            var samples = free.SampleMessages.OrderBy(s => s.Key, StringComparer.Ordinal).ToList();
            var response = new SessionCopyResponse
            {
                NewSessionId = plan.NewSessionId,
                SourceTenantId = source,
                SourceSessionId = sourceSession,
                TargetTenantId = target,
                TargetDomain = targetDomain,
                Scrub = scrub,
                TimeShiftDays = days,
                TimeChanges = plan.TimeChanges,
                RowsByTable = plan.RowsByTable(),
                InventoryCounters = plan.Counters.Count,
                Replacements = Cap("replacements", plan.Replacements, MaxListedReplacements),
                Unresolved = Cap("unresolved", plan.Unresolved, MaxListedUnresolved),
                Leaks = Cap("leaks", plan.Leaks, MaxListedLeaks),
                Blockers = Cap("blockers", plan.Blockers, MaxListedBlockers),
                FreeStrings = new SessionCopyFreeStrings
                {
                    EventSources = Cap("eventSources", free.EventSources, MaxListedEventSources),
                    AppNames = Cap("appNames", free.AppNames, MaxListedAppNames),
                    SoftwareNames = Cap("softwareNames", free.SoftwareNames, MaxListedSoftwareNames),
                    FailureReason = free.FailureReason,
                    SampleMessages = Cap("sampleMessages", samples, MaxListedSampleMessages).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal),
                    SourceNotes = free.SourceNotes.Select(n => n.Length > MaxSourceNoteChars ? n.Substring(0, MaxSourceNoteChars) + "…" : n).ToList(),
                },
                SessionRow = plan.SessionRow,
            };
            response.Omitted = omitted.Count > 0 ? omitted : null;
            return response;
        }

        private static SessionCopyResult Fail(HttpStatusCode status, string code, string error, string? hint = null)
            => SessionCopyResult.Fail(status, code, error, hint);
    }
}
