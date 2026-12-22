using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>The source session as the copy reads it: every row the deletion of the session would find.</summary>
    internal sealed class SessionCopySource
    {
        public required string TenantId { get; init; }
        public required string SessionId { get; init; }

        /// <summary>The rows the copy writes, in manifest order (the session's own annotations and lookup row excluded).</summary>
        public required List<SessionCopyRow> Rows { get; init; }

        /// <summary>The software inventory keys the session contributes (its contributions row, decoded).</summary>
        public required List<DeletionDecrementKey> InventoryKeys { get; init; }

        /// <summary>The source tenant's software inventory rows of those keys, by row key; a missing one is absent.</summary>
        public Dictionary<string, TableEntity> InventoryRows { get; } = new(StringComparer.Ordinal);

        /// <summary>The source session's notes ("lane: note"); reported, never copied.</summary>
        public required List<string> SourceNotes { get; init; }

        /// <summary>Manifest tables with rows the copy does not know.</summary>
        public required List<string> UnknownTables { get; init; }

        public SessionCopyRow? SessionRow => Rows.FirstOrDefault(r => r.Table == Constants.TableNames.Sessions);

        public static SessionCopySource FromManifest(DeletionManifest manifest)
        {
            var rows = new List<SessionCopyRow>();
            var notes = new List<string>();
            var unknown = new SortedSet<string>(StringComparer.Ordinal);
            var keys = new List<DeletionDecrementKey>();
            foreach (var step in manifest.Steps.OrderBy(s => s.Order))
            {
                if (step.Class == DeletionStepClass.Aggregate)
                {
                    keys.AddRange(step.Decrements ?? new List<DeletionDecrementKey>());
                    continue;
                }
                foreach (var dump in step.Rows)
                {
                    var table = step.Table ?? DeletionTombstoneTables.Resolve(dump);
                    if (!SessionCopyTables.Known.Contains(table))
                    {
                        unknown.Add(table);
                        continue;
                    }
                    var row = SessionCopyRow.FromDump(table, dump);
                    if (SessionCopyTables.IsReportOnly(table))
                        notes.Add(SourceNote(row));
                    else if (!SessionCopyTables.IsGenerated(table))
                        rows.Add(row);
                }
            }
            return new SessionCopySource
            {
                TenantId = manifest.TenantId,
                SessionId = manifest.SessionId,
                Rows = rows,
                InventoryKeys = keys,
                SourceNotes = notes,
                UnknownTables = unknown.ToList(),
            };
        }

        private static string SourceNote(SessionCopyRow row)
        {
            var lane = row.GetString("Lane") ?? row.RowKey;
            var verdict = row.GetString("Verdict");
            var note = row.GetString("Note") ?? string.Empty;
            return lane + ": " + (string.IsNullOrEmpty(verdict) ? string.Empty : "[" + verdict + "] ") + note;
        }
    }

    /// <summary>Everything the planner needs; the planner itself reads and writes nothing.</summary>
    internal sealed class SessionCopyPlanInput
    {
        public required SessionCopySource Source { get; init; }
        public required string TargetTenantId { get; init; }
        public string? SourceDomain { get; init; }
        public string? TargetDomain { get; init; }
        public string? SourceOrganizationName { get; init; }
        public string? TargetOrganizationName { get; init; }
        public required string NewSessionId { get; init; }
        public required bool Scrub { get; init; }
        public required int TimeShiftDays { get; init; }
        public required bool AllowFuture { get; init; }
        public SessionCopyGeo? Geo { get; init; }
        public string? Note { get; init; }
        public required IReadOnlyList<SessionCopyReplacement> Replacements { get; init; }
        public required IReadOnlyList<string> NamePool { get; init; }
        public required DateTime NowUtc { get; init; }
    }

    /// <summary>What a copy writes, and the report on it.</summary>
    internal sealed class SessionCopyPlan
    {
        public required string NewSessionId { get; init; }

        /// <summary>Every row the copy inserts, the generated lookup and handle included, annotations excluded.</summary>
        public required List<SessionCopyRow> Rows { get; init; }

        /// <summary>The target's software inventory counters the copy adds one to.</summary>
        public required List<SoftwareInventoryItem> Counters { get; init; }

        /// <summary>The operator note of the copy.</summary>
        public string? Note { get; init; }

        /// <summary>The replacements in effect, longest first.</summary>
        public required List<SessionCopyReplacement> Replacements { get; init; }

        public required List<SessionCopyFinding> Unresolved { get; init; }
        public required List<SessionCopyLeak> Leaks { get; init; }
        public required List<string> Blockers { get; init; }
        public required SessionCopyFreeStrings FreeStrings { get; init; }
        public required List<SessionCopyTimeChange> TimeChanges { get; init; }
        public required Dictionary<string, string> SessionRow { get; init; }
        public required string Fingerprint { get; init; }

        public bool IsClean => Unresolved.Count == 0 && Leaks.Count == 0 && Blockers.Count == 0;

        /// <summary>Rows per table as the copy writes them, the two annotations included.</summary>
        public Dictionary<string, int> RowsByTable()
        {
            var counts = Rows
                .GroupBy(r => r.Table, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            counts[Constants.TableNames.SessionAnnotations] = string.IsNullOrEmpty(Note) ? 1 : 2;
            return counts;
        }
    }

    /// <summary>
    /// Turns a source session into the rows of its copy: replacements in one pass over every value and key, the time
    /// shift, new event ids, the inventory counters under their rewritten names, and the checks that decide whether
    /// the plan can be written. Pure: the same input gives the same plan and the same fingerprint.
    /// </summary>
    internal static class SessionCopyPlanner
    {
        /// <summary>Table Storage takes at most 64 KiB (32,768 UTF-16 characters) per string property.</summary>
        internal const int MaxStringChars = 32_000;

        /// <summary>The time columns of the session row: reported, and none may end up after now without allowFuture.</summary>
        internal static readonly string[] SessionTimeColumns =
            { "StartedAt", "CompletedAt", "LastEventAt", "LastIngestAt", "ResumedAt", "StalledAt" };

        // Columns of the session and index rows that describe the source's state or people, not the enrollment.
        private static readonly HashSet<string> DroppedSessionColumns = new(StringComparer.Ordinal)
        {
            "DeletionState", "PendingDeletionManifestId", "DiagnosticsBlobName", "DiagnosticsBlobDestination",
        };

        private static readonly string[] DroppedSessionColumnPrefixes = { "Owner", "PendingActions" };

        // The network operator of the session's location.
        private static readonly string[] NetworkColumns = { "GeoAsn", "GeoAsOrg" };
        private static readonly string[] NetworkEventKeys = { "asn", "asOrg" };

        private static readonly Regex NetworkSuffix = new(@", network [^)]*\)$", RegexOptions.CultureInvariant, SessionCopyReplacer.MatchTimeout);

        // Written by the orphan sweep on a handle it is clearing; a copy starts unclaimed.
        private const string HandleInventoryDecrementedColumn = "InventoryDecremented";

        private const string DeviceLocationEventType = "device_location";

        private static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static SessionCopyPlan Build(SessionCopyPlanInput input)
        {
            var source = input.Source;
            var newSid = input.NewSessionId;
            var target = input.TargetTenantId;
            var days = input.TimeShiftDays;
            var sameTenant = string.Equals(source.TenantId, target, StringComparison.OrdinalIgnoreCase);
            var blockers = new List<string>();

            foreach (var table in source.UnknownTables)
                blockers.Add($"The session has rows in table {table}, which the copy does not know yet.");

            var sessionSource = source.SessionRow;
            if (sessionSource == null)
                blockers.Add("The session has no Sessions row.");

            // ---- replacements: the copy's own, the scanner's suggestions, then the caller's ----
            var overrides = input.Replacements.ToDictionary(r => r.From, r => r.To, StringComparer.OrdinalIgnoreCase);
            var suggestions = new List<SessionCopySuggestion>
            {
                new(SessionCopyReplacementKinds.Session, source.SessionId, newSid),
            };
            if (!sameTenant)
                suggestions.Add(new SessionCopySuggestion(SessionCopyReplacementKinds.Tenant, source.TenantId, target));
            if (input.Scrub)
            {
                suggestions.AddRange(SessionIdentityScanner.Scan(new SessionIdentityScanInput
                {
                    NewSessionId = newSid,
                    SameTenant = sameTenant,
                    SourceDomain = input.SourceDomain,
                    TargetDomain = input.TargetDomain,
                    SourceOrganizationName = input.SourceOrganizationName,
                    TargetOrganizationName = input.TargetOrganizationName,
                    NamePool = input.NamePool,
                    DeviceName = sessionSource?.GetString("DeviceName"),
                    SerialNumber = sessionSource?.GetString("SerialNumber"),
                    AutopilotDeviceId = sessionSource?.GetString("AutopilotDeviceId"),
                    Strings = ScanStrings(source).ToList(),
                    Events = source.Rows
                        .Where(r => r.Table == Constants.TableNames.Events)
                        .Select(r => (r.GetString("EventType") ?? string.Empty, r.GetString("DataJson") ?? string.Empty))
                        .Where(e => e.Item1 is "local_admin_analysis" or "autopilot_profile")
                        .ToList(),
                    Overrides = overrides,
                }));
            }
            var (replacements, unresolved) = Merge(suggestions, input.Replacements);
            var replacer = new SessionCopyReplacer(replacements.Select(r => new KeyValuePair<string, string>(r.From, r.To)));

            // ---- rows ----
            var rows = new List<SessionCopyRow>();
            foreach (var sourceRow in source.Rows)
                rows.Add(Transform(sourceRow, input, replacer, blockers));

            var sessionsIndex = rows.FirstOrDefault(r => r.Table == Constants.TableNames.SessionsIndex);
            var session = rows.FirstOrDefault(r => r.Table == Constants.TableNames.Sessions);
            if (session != null)
            {
                // The index back-pointer follows the index row's (rewritten, shifted) key.
                if (sessionsIndex != null)
                    session.Values["IndexRowKey"] = sessionsIndex.RowKey;
                else if (session.GetString("IndexRowKey") is { } indexRowKey)
                    session.Values["IndexRowKey"] = SessionCopyTimeShift.ShiftInvertedTicksRowKey(indexRowKey, days);
            }

            var lookup = new SessionCopyRow(Constants.TableNames.SessionTenantLookup, newSid, "tenant");
            lookup.Values["TenantId"] = target;
            rows.Add(lookup);

            if (!rows.Any(r => r.Table == Constants.TableNames.EventSessionIndex))
                rows.Add(GeneratedHandle(target, newSid, sessionSource, rows, days));

            // ---- software inventory: counters and the contributions row under the rewritten names ----
            var counters = new List<SoftwareInventoryItem>();
            var counterKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in source.InventoryKeys)
            {
                var vendor = NormalizedKeyPart(key.Vendor, replacer);
                var name = NormalizedKeyPart(key.Name, replacer);
                var version = NormalizedKeyPart(key.Version, replacer);
                var rowKey = TableStorageService.BuildSoftwareInventoryRowKey(vendor, name, version);
                if (string.IsNullOrWhiteSpace(rowKey) || rowKey == "::" || !counterKeys.Add(rowKey))
                    continue;
                source.InventoryRows.TryGetValue(
                    TableStorageService.BuildSoftwareInventoryRowKey(key.Vendor ?? string.Empty, key.Name ?? string.Empty, key.Version ?? string.Empty),
                    out var meta);
                var cpe = StringOf(meta, "CpeUri");
                counters.Add(new SoftwareInventoryItem
                {
                    NormalizedVendor = vendor,
                    NormalizedName = name,
                    NormalizedVersion = version,
                    DisplayName = replacer.Replace(StringOf(meta, "DisplayName") ?? key.Name ?? string.Empty),
                    Publisher = replacer.Replace(StringOf(meta, "Publisher") ?? string.Empty),
                    RegistrySource = replacer.Replace(StringOf(meta, "RegistrySource") ?? string.Empty),
                    NormalizationConfidence = StringOf(meta, "NormalizationConfidence") ?? string.Empty,
                    CpeUri = cpe == null ? null : replacer.Replace(cpe),
                });
            }
            var contributions = rows.FirstOrDefault(r => r.Table == Constants.TableNames.SessionInventoryContributions);
            if (contributions != null)
            {
                var encoded = SoftwareKeysJsonCodec.Encode(counters.Select(c => c.ToDecrementKey()));
                contributions.Values[SessionCopyTables.ContributionKeysColumn] = encoded.Encoded;
                contributions.Values["IsCompressed"] = encoded.IsCompressed;
                contributions.Values["KeyCount"] = encoded.KeyCount;
            }
            else if (counters.Count > 0)
            {
                blockers.Add("The session contributes software inventory but has no contributions row.");
            }

            var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note!.Trim();

            // ---- checks ----
            CheckKeys(rows, target, newSid, blockers);
            CheckSizes(rows, blockers);
            var timeChanges = TimeChanges(sessionSource, session, days);
            if (!input.AllowFuture)
            {
                foreach (var change in timeChanges.Where(c => DateTime.TryParse(c.To, CultureInfo.InvariantCulture,
                             DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var to) && to > input.NowUtc))
                    blockers.Add($"The time shift puts {change.Column} after now ({change.To}); pass allowFuture to accept that.");
            }

            var needles = replacements
                .Select(r => r.From)
                .Where(from => !string.Equals(from, target, StringComparison.OrdinalIgnoreCase));
            var leaks = FindLeaks(new SessionCopyLeakScanner(needles), rows, counters, note, target, newSid);

            return new SessionCopyPlan
            {
                NewSessionId = newSid,
                Rows = rows,
                Counters = counters,
                Note = note,
                Replacements = replacements
                    .OrderByDescending(r => r.From.Length)
                    .ThenBy(r => r.From, StringComparer.Ordinal)
                    .ToList(),
                Unresolved = unresolved,
                Leaks = leaks,
                Blockers = blockers,
                FreeStrings = FreeStrings(rows, counters, source.SourceNotes),
                TimeChanges = timeChanges,
                SessionRow = session == null ? new Dictionary<string, string>() : Describe(session),
                Fingerprint = Fingerprint(input, rows, counters, note),
            };
        }

        /// <summary>
        /// The suggestions with the caller's replacements on top: a caller value replaces the suggestion for the same
        /// source value (its kind stays), a value nobody suggested is <c>manual</c>, and a replacement equal to its
        /// source value (ignoring case) keeps the value. A suggestion still without a replacement is unresolved.
        /// </summary>
        internal static (List<SessionCopyReplacement> Replacements, List<SessionCopyFinding> Unresolved) Merge(
            IReadOnlyList<SessionCopySuggestion> suggestions, IReadOnlyList<SessionCopyReplacement> callers)
        {
            var merged = new List<(string Kind, string From, string? To)>();
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in suggestions)
            {
                if (index.ContainsKey(s.From))
                    continue;
                index[s.From] = merged.Count;
                merged.Add((s.Kind, s.From, s.To));
            }

            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in callers)
            {
                if (string.Equals(c.From, c.To, StringComparison.OrdinalIgnoreCase))
                {
                    kept.Add(c.From);
                    continue;
                }
                if (index.TryGetValue(c.From, out var i))
                    merged[i] = (merged[i].Kind, merged[i].From, c.To);
                else
                {
                    index[c.From] = merged.Count;
                    merged.Add((SessionCopyReplacementKinds.Manual, c.From, c.To));
                }
            }

            var replacements = new List<SessionCopyReplacement>();
            var unresolved = new List<SessionCopyFinding>();
            foreach (var (kind, from, to) in merged)
            {
                if (kept.Contains(from))
                    continue;
                if (to == null)
                    unresolved.Add(new SessionCopyFinding { Kind = kind, Value = from });
                else
                    replacements.Add(new SessionCopyReplacement { From = from, To = to, Kind = kind });
            }
            return (replacements, unresolved);
        }

        private static SessionCopyRow Transform(SessionCopyRow source, SessionCopyPlanInput input, SessionCopyReplacer replacer, List<string> blockers)
        {
            var days = input.TimeShiftDays;
            var table = source.Table;
            var isSessionRow = table == Constants.TableNames.Sessions || table == Constants.TableNames.SessionsIndex;
            var row = new SessionCopyRow(table, replacer.Replace(source.PartitionKey), replacer.Replace(source.RowKey));
            row.ChunkedColumns.UnionWith(source.ChunkedColumns);

            foreach (var (column, value) in source.Values)
            {
                if (isSessionRow && (DroppedSessionColumns.Contains(column)
                                     || DroppedSessionColumnPrefixes.Any(p => column.StartsWith(p, StringComparison.Ordinal))))
                    continue;
                if (table == Constants.TableNames.EventSessionIndex && column == HandleInventoryDecrementedColumn)
                    continue;

                switch (value)
                {
                    case string text:
                        row.Values[column] = SessionCopyTimeShift.ShiftText(replacer.Replace(text), days);
                        break;
                    case Guid guid:
                        var replaced = replacer.Replace(guid.ToString("D"));
                        if (Guid.TryParse(replaced, out var newGuid))
                            row.Values[column] = newGuid;
                        else
                        {
                            row.Values[column] = guid;
                            blockers.Add($"{table}.{column} holds a GUID; its replacement \"{replaced}\" is none.");
                        }
                        break;
                    case DateTime time:
                        row.Values[column] = SessionCopyTimeShift.ShiftDateTime(time, days);
                        break;
                    default:
                        row.Values[column] = value;
                        break;
                }
            }

            if (table == Constants.TableNames.Events)
            {
                row.RowKey = SessionCopyTimeShift.ShiftEventRowKey(row.RowKey, days);
                if (source.GetString("EventId") is { Length: > 0 } eventId)
                    row.Values["EventId"] = NameBasedGuid(Guid.Parse(input.NewSessionId), eventId).ToString("D");
            }
            else if (table == Constants.TableNames.SessionsIndex || table == Constants.TableNames.EventTypeIndex)
            {
                row.RowKey = SessionCopyTimeShift.ShiftInvertedTicksRowKey(row.RowKey, days);
            }

            var dropNetwork = input.Scrub || input.Geo != null;
            if (isSessionRow)
            {
                if (dropNetwork)
                {
                    foreach (var column in NetworkColumns)
                        row.Values.Remove(column);
                }
                if (input.Geo is { } geo)
                {
                    row.Values["GeoCity"] = geo.City;
                    row.Values["GeoRegion"] = geo.Region;
                    row.Values["GeoCountry"] = geo.Country;
                    row.Values["GeoLoc"] = GeoLoc(geo);
                }
            }
            else if (table == Constants.TableNames.Events && dropNetwork
                     && string.Equals(row.GetString("EventType"), DeviceLocationEventType, StringComparison.Ordinal))
            {
                RewriteDeviceLocation(row, input.Geo);
            }
            return row;
        }

        private static void RewriteDeviceLocation(SessionCopyRow row, SessionCopyGeo? geo)
        {
            JsonObject? data = null;
            try
            {
                data = JsonNode.Parse(row.GetString("DataJson") ?? "{}") as JsonObject;
            }
            catch (JsonException)
            {
                // Unparseable data stays as it is; only the message is rewritten.
            }
            data ??= new JsonObject();
            var via = data["source"] is JsonValue sourceValue && sourceValue.TryGetValue<string>(out var s) && s.Length > 0 ? s : "ipinfo";
            if (geo != null)
            {
                data["city"] = geo.City;
                data["region"] = geo.Region;
                data["country"] = geo.Country;
                data["loc"] = GeoLoc(geo);
            }
            foreach (var key in NetworkEventKeys)
                data.Remove(key);
            row.Values["DataJson"] = data.ToJsonString(RelaxedJson);
            row.Values["Message"] = geo != null
                ? $"Device location: {geo.City}, {geo.Region}, {geo.Country} (via {via})"
                : NetworkSuffix.Replace(row.GetString("Message") ?? string.Empty, ")");
        }

        /// <summary>
        /// A part of a normalized inventory key after the replacements. Normalized names are lower case: a part that
        /// was lower case stays lower case, or the copy would count the program under a key no ingest ever writes.
        /// </summary>
        private static string NormalizedKeyPart(string? value, SessionCopyReplacer replacer)
        {
            var text = value ?? string.Empty;
            var replaced = replacer.Replace(text);
            return string.Equals(text, text.ToLowerInvariant(), StringComparison.Ordinal) ? replaced.ToLowerInvariant() : replaced;
        }

        internal static string GeoLoc(SessionCopyGeo geo)
            => geo.Latitude.ToString("0.####", CultureInfo.InvariantCulture) + "," + geo.Longitude.ToString("0.####", CultureInfo.InvariantCulture);

        /// <summary>
        /// The handle of a session without one (a session that never ingested an event). Its LastIngestAt comes from
        /// the session row, so the plan stays the same between dry run and copy.
        /// </summary>
        private static SessionCopyRow GeneratedHandle(string target, string newSid, SessionCopyRow? sourceSession, List<SessionCopyRow> rows, int days)
        {
            var last = new[] { "LastIngestAt", "LastEventAt", "StartedAt" }
                .Select(c => sourceSession != null && sourceSession.Values.TryGetValue(c, out var v) && v is DateTime dt ? (DateTime?)dt : null)
                .FirstOrDefault(v => v != null);
            var handle = new SessionCopyRow(Constants.TableNames.EventSessionIndex, target, newSid);
            handle.Values["LastIngestAt"] = last is { } at
                ? SessionCopyTimeShift.ShiftDateTime(at, days)
                : new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            handle.Values["EventCount"] = rows.Count(r => r.Table == Constants.TableNames.Events);
            return handle;
        }

        /// <summary>Every row lands in the target tenant under the new session id, with keys Table Storage accepts.</summary>
        private static void CheckKeys(List<SessionCopyRow> rows, string target, string newSid, List<string> blockers)
        {
            var problems = new List<string>();
            foreach (var row in rows)
            {
                var inTarget = row.Table == Constants.TableNames.SessionTenantLookup
                    ? string.Equals(row.PartitionKey, newSid, StringComparison.OrdinalIgnoreCase)
                      && string.Equals(row.GetString("TenantId"), target, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(row.PartitionKey, target, StringComparison.OrdinalIgnoreCase)
                      || row.PartitionKey.StartsWith(target + "_", StringComparison.OrdinalIgnoreCase);
                var ownsKey = row.PartitionKey.Contains(newSid, StringComparison.OrdinalIgnoreCase)
                              || row.RowKey.Contains(newSid, StringComparison.OrdinalIgnoreCase);
                var storable = IsStorableKey(row.PartitionKey) && IsStorableKey(row.RowKey);
                if (!inTarget || !ownsKey || !storable)
                    problems.Add($"{row.Table} {row.PartitionKey}/{row.RowKey}");
            }
            if (problems.Count > 0)
            {
                blockers.Add("These rows would not land in the target tenant under the new session id: "
                             + string.Join("; ", problems.Take(10))
                             + (problems.Count > 10 ? $"; and {problems.Count - 10} more" : string.Empty));
            }
        }

        private static bool IsStorableKey(string key)
            => key.Length > 0 && key.Length <= 1024 && !key.Any(c => char.IsControl(c) || TableKeySanitizer.IsRejectedInKeys(c));

        private static void CheckSizes(List<SessionCopyRow> rows, List<string> blockers)
        {
            foreach (var row in rows)
            {
                foreach (var (column, value) in row.Values)
                {
                    if (value is string text && text.Length > MaxStringChars && !row.IsChunked(column))
                        blockers.Add($"{row.Table}.{column} of row {row.RowKey} would be {text.Length} characters after the replacements; Table Storage takes at most {MaxStringChars}.");
                }
                var bytes = TableTransactionBatcher.EstimateEntityBytes(row.ToEntity());
                if (bytes > TableTransactionBatcher.EntityByteLimit)
                    blockers.Add($"{row.Table} row {row.RowKey} would be about {bytes} bytes, above the {TableTransactionBatcher.EntityByteLimit}-byte row limit.");
            }
        }

        private static List<SessionCopyTimeChange> TimeChanges(SessionCopyRow? source, SessionCopyRow? copy, int days)
        {
            var changes = new List<SessionCopyTimeChange>();
            if (source == null || copy == null)
                return changes;
            foreach (var column in SessionTimeColumns)
            {
                if (!source.Values.TryGetValue(column, out var before) || !copy.Values.TryGetValue(column, out var after))
                    continue;
                var from = TimeText(before);
                var to = TimeText(after);
                if (from != null && to != null)
                    changes.Add(new SessionCopyTimeChange { Column = column, From = from, To = to });
            }
            return days == 0 ? changes.Where(c => c.From != c.To).ToList() : changes;
        }

        private static string? TimeText(object? value) => value switch
        {
            DateTime dt => dt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
            string s when s.Length > 0 => s,
            _ => null,
        };

        private static List<SessionCopyLeak> FindLeaks(
            SessionCopyLeakScanner scanner, List<SessionCopyRow> rows, List<SoftwareInventoryItem> counters, string? note,
            string target, string newSid)
        {
            var leaks = new List<SessionCopyLeak>();
            void Scan(string table, string pk, string rk, string column, string? text)
            {
                if (string.IsNullOrEmpty(text))
                    return;
                foreach (var match in scanner.Find(text))
                {
                    leaks.Add(new SessionCopyLeak
                    {
                        Table = table,
                        PartitionKey = pk,
                        RowKey = rk,
                        Column = column,
                        Value = match.Value,
                        Context = SessionCopyLeakScanner.Context(text, match),
                    });
                }
            }

            foreach (var row in rows)
            {
                Scan(row.Table, row.PartitionKey, row.RowKey, "PartitionKey", row.PartitionKey);
                Scan(row.Table, row.PartitionKey, row.RowKey, "RowKey", row.RowKey);
                foreach (var (column, value) in row.Values)
                {
                    if (SessionCopyTables.IsEncodedColumn(row.Table, column))
                        continue;
                    Scan(row.Table, row.PartitionKey, row.RowKey, column, value switch
                    {
                        string s => s,
                        Guid g => g.ToString("D"),
                        _ => null,
                    });
                }
            }
            foreach (var counter in counters)
            {
                var rk = TableStorageService.BuildSoftwareInventoryRowKey(counter.NormalizedVendor, counter.NormalizedName, counter.NormalizedVersion);
                Scan(Constants.TableNames.SoftwareInventory, target, rk, "RowKey", rk);
                Scan(Constants.TableNames.SoftwareInventory, target, rk, "DisplayName", counter.DisplayName);
                Scan(Constants.TableNames.SoftwareInventory, target, rk, "Publisher", counter.Publisher);
                Scan(Constants.TableNames.SoftwareInventory, target, rk, "RegistrySource", counter.RegistrySource);
                Scan(Constants.TableNames.SoftwareInventory, target, rk, "CpeUri", counter.CpeUri);
            }
            Scan(Constants.TableNames.SessionAnnotations, target, newSid + "_" + AnnotationLanes.Operator, "Note", note);
            return leaks;
        }

        private static SessionCopyFreeStrings FreeStrings(List<SessionCopyRow> rows, List<SoftwareInventoryItem> counters, List<string> sourceNotes)
        {
            var events = rows.Where(r => r.Table == Constants.TableNames.Events).OrderBy(r => r.RowKey, StringComparer.Ordinal).ToList();
            var samples = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var e in events)
            {
                var type = e.GetString("EventType") ?? string.Empty;
                if (type.Length == 0 || samples.ContainsKey(type))
                    continue;
                var message = (e.GetString("Message") ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
                samples[type] = Shorten(message, 160);
            }
            return new SessionCopyFreeStrings
            {
                EventSources = Distinct(events.Select(e => e.GetString("Source"))),
                AppNames = Distinct(rows.Where(r => r.Table == Constants.TableNames.AppInstallSummaries).Select(r => r.GetString("AppName"))),
                SoftwareNames = Distinct(counters.Select(c => c.DisplayName)),
                FailureReason = rows.FirstOrDefault(r => r.Table == Constants.TableNames.Sessions)?.GetString("FailureReason"),
                SampleMessages = samples,
                SourceNotes = sourceNotes,
            };
        }

        private static List<string> Distinct(IEnumerable<string?> values)
            => values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();

        private static Dictionary<string, string> Describe(SessionCopyRow row)
            => row.Values
                .OrderBy(v => v.Key, StringComparer.Ordinal)
                .ToDictionary(v => v.Key, v =>
                {
                    var text = v.Value switch
                    {
                        DateTime dt => dt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                        null => string.Empty,
                        _ => Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? string.Empty,
                    };
                    return Shorten(text, 120);
                }, StringComparer.Ordinal);

        /// <summary>The ellipsis tells a reader of the plan that the value goes on (a cut JSON column looks broken).</summary>
        internal static string Shorten(string value, int max) => value.Length > max ? value.Substring(0, max) + "…" : value;

        private static string Fingerprint(SessionCopyPlanInput input, List<SessionCopyRow> rows, List<SoftwareInventoryItem> counters, string? note)
        {
            using var fingerprint = new SessionCopyFingerprint();
            fingerprint.Add("version", "1");
            fingerprint.Add("source", input.Source.TenantId + "/" + input.Source.SessionId);
            fingerprint.Add("target", input.TargetTenantId + "/" + input.NewSessionId);
            fingerprint.Add("scrub", input.Scrub ? "on" : "off");
            fingerprint.Add("shift", input.TimeShiftDays.ToString(CultureInfo.InvariantCulture));
            fingerprint.Add("note", note);
            foreach (var row in rows
                         .OrderBy(r => r.Table, StringComparer.Ordinal)
                         .ThenBy(r => r.PartitionKey, StringComparer.Ordinal)
                         .ThenBy(r => r.RowKey, StringComparer.Ordinal))
                fingerprint.AddRow(row);
            foreach (var c in counters.OrderBy(c => TableStorageService.BuildSoftwareInventoryRowKey(c.NormalizedVendor, c.NormalizedName, c.NormalizedVersion), StringComparer.Ordinal))
            {
                fingerprint.Add("counter", string.Join("\u001f", c.NormalizedVendor, c.NormalizedName, c.NormalizedVersion,
                    c.DisplayName, c.Publisher, c.RegistrySource, c.NormalizationConfidence, c.CpeUri ?? "\u0000"));
            }
            return fingerprint.Finish();
        }

        /// <summary>The strings the scanner reads: every string value and key, and the inventory names the copy writes.</summary>
        private static IEnumerable<string> ScanStrings(SessionCopySource source)
        {
            foreach (var row in source.Rows)
            {
                yield return row.PartitionKey;
                yield return row.RowKey;
                foreach (var value in row.Values.Values)
                {
                    if (value is string s)
                        yield return s;
                }
            }
            foreach (var key in source.InventoryKeys)
            {
                yield return key.Vendor ?? string.Empty;
                yield return key.Name ?? string.Empty;
                yield return key.Version ?? string.Empty;
            }
            foreach (var meta in source.InventoryRows.Values)
            {
                foreach (var column in new[] { "DisplayName", "Publisher", "RegistrySource", "CpeUri" })
                {
                    if (StringOf(meta, column) is { } s)
                        yield return s;
                }
            }
        }

        private static string? StringOf(TableEntity? entity, string column)
            => entity != null && entity.TryGetValue(column, out var value) ? value as string : null;

        /// <summary>RFC 4122 version 5 (SHA-1, name-based) GUID: the same event id in the same copy gets the same new id.</summary>
        internal static Guid NameBasedGuid(Guid ns, string name)
        {
            Span<byte> namespaceBytes = stackalloc byte[16];
            ns.TryWriteBytes(namespaceBytes, bigEndian: true, out _);
            var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
            var data = new byte[16 + nameBytes.Length];
            namespaceBytes.CopyTo(data);
            nameBytes.CopyTo(data, 16);
            // SHA-1 is what RFC 4122 specifies for version 5; the result is an identifier, not a security hash.
            var hash = SHA1.HashData(data);
            hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            return new Guid(hash.AsSpan(0, 16), bigEndian: true);
        }
    }
}
