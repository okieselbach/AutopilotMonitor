using Azure;
using Azure.Data.Tables;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Pagination;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Vulnerability;
using AutopilotMonitor.Shared.Pagination;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    public partial class TableStorageService
    {
        // ===== EVENT TYPE INDEX =====

        /// <summary>
        /// Upserts entries into the EventTypeIndex table for each distinct event type in the batch.
        /// PartitionKey = {tenantId}_{eventType}, RowKey = {invertedTicks}_{sessionId}
        /// This enables efficient "find all sessions with event X" queries.
        /// </summary>
        public async Task UpsertEventTypeIndexBatchAsync(string tenantId, string sessionId, IEnumerable<AutopilotMonitor.Shared.Models.EnrollmentEvent> events)
        {
            try
            {
                var eventList = events.ToList();
                if (eventList.Count == 0) return;

                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.EventTypeIndex);

                // Obtain stable StartedAt for deterministic RowKey (one GET per batch call)
                DateTime startedAt;
                try
                {
                    var sessionsTable = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
                    var sessionEntity = await sessionsTable.GetEntityAsync<TableEntity>(tenantId, sessionId,
                        select: new[] { "StartedAt" });
                    startedAt = sessionEntity.Value.GetDateTimeOffset("StartedAt")?.UtcDateTime ?? DateTime.UtcNow;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    startedAt = eventList.Min(e => e.Timestamp);
                }

                // Same shape as the SessionsIndex key so per-event-type listings share the
                // newest-first ordering (partial-class sibling in TableStorageService.Sessions.cs).
                var rowKey = ComputeIndexRowKey(startedAt, sessionId);

                var groups = eventList.GroupBy(e => e.EventType);

                foreach (var group in groups)
                {
                    var eventType = group.Key;
                    var partitionKey = $"{tenantId}_{eventType}";

                    var batchMaxSeverity = (int)group.Max(e => e.Severity);
                    var batchSources = group
                        .Where(e => !string.IsNullOrEmpty(e.Source))
                        .Select(e => e.Source!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    for (int retry = 0; retry < 3; retry++)
                    {
                        try
                        {
                            int existingMaxSeverity = -2;
                            var existingSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            ETag etag = default;
                            bool exists = false;

                            try
                            {
                                var existing = await tableClient.GetEntityAsync<TableEntity>(partitionKey, rowKey);
                                existingMaxSeverity = existing.Value.GetInt32("MaxSeverity") ?? -2;
                                var sourcesStr = existing.Value.GetString("Sources") ?? "";
                                if (!string.IsNullOrEmpty(sourcesStr))
                                {
                                    foreach (var s in sourcesStr.Split(','))
                                        existingSources.Add(s.Trim());
                                }
                                etag = existing.Value.ETag;
                                exists = true;
                            }
                            catch (RequestFailedException ex2) when (ex2.Status == 404) { }

                            var mergedMaxSeverity = Math.Max(existingMaxSeverity, batchMaxSeverity);
                            existingSources.UnionWith(batchSources);
                            var mergedSources = string.Join(",", existingSources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                            var mergedSeverityName = ((AutopilotMonitor.Shared.Models.EventSeverity)mergedMaxSeverity).ToString();

                            var entity = new TableEntity(partitionKey, rowKey)
                            {
                                ["SessionId"] = sessionId,
                                ["TenantId"] = tenantId,
                                ["EventType"] = eventType,
                                ["MaxSeverity"] = mergedMaxSeverity,
                                ["MaxSeverityName"] = mergedSeverityName,
                                ["Sources"] = mergedSources,
                            };

                            if (exists)
                                await tableClient.UpdateEntityAsync(entity, etag, TableUpdateMode.Replace);
                            else
                                await tableClient.UpsertEntityAsync(entity);

                            break;
                        }
                        catch (RequestFailedException ex3) when (ex3.Status == 412 && retry < 2)
                        {
                            // ETag conflict — retry with fresh read
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to upsert EventTypeIndex for session {SessionId}", sessionId);
            }
        }

        // ===== DEVICE SNAPSHOT =====

        private static readonly HashSet<string> _deviceSnapshotEventTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "tpm_status",
            "autopilot_profile",
            "secureboot_status",
            "bitlocker_status",
            "hardware_spec",
            "network_interface_info",
            "aad_join_status"
        };

        /// <summary>
        /// Upserts a DeviceSnapshot entry for the session using one Props_{eventType} JSON column
        /// per device event type. This stores ALL properties (including arrays) without explicit mapping.
        /// New agent properties become searchable automatically — zero code changes required.
        /// Existing columns are preserved (first-seen wins) via merge-on-write.
        /// </summary>
        public async Task UpsertDeviceSnapshotAsync(string tenantId, string sessionId, IEnumerable<AutopilotMonitor.Shared.Models.EnrollmentEvent> events)
        {
            try
            {
                var relevantEvents = events.Where(e => _deviceSnapshotEventTypes.Contains(e.EventType)).ToList();
                if (relevantEvents.Count == 0) return;

                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.DeviceSnapshot);

                TableEntity entity;
                try
                {
                    var existing = await tableClient.GetEntityAsync<TableEntity>(tenantId, sessionId);
                    entity = existing.Value;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    entity = new TableEntity(tenantId, sessionId)
                    {
                        ["SessionId"] = sessionId,
                        ["TenantId"] = tenantId,
                    };
                }

                foreach (var evt in relevantEvents)
                {
                    if (evt.Data == null || evt.Data.Count == 0) continue;

                    var columnName = $"Props_{evt.EventType}";

                    // First-seen wins: don't overwrite existing event data
                    if (entity.ContainsKey(columnName) && entity.GetString(columnName) != null)
                        continue;

                    try
                    {
                        var data = evt.Data;

                        // Compute derived values for hardware_spec
                        if (evt.EventType.Equals("hardware_spec", StringComparison.OrdinalIgnoreCase))
                        {
                            var hasSSD = DetectHasSSD(data);
                            if (hasSSD.HasValue && !data.ContainsKey("hasSSD"))
                                data["hasSSD"] = hasSSD.Value;
                        }

                        var json = System.Text.Json.JsonSerializer.Serialize(data);

                        // Size guard: warn if approaching 64 KB column limit
                        if (json.Length > 50_000)
                        {
                            _logger.LogWarning(
                                "DeviceSnapshot column {Column} for session {SessionId} is {Size} bytes (approaching 64KB limit)",
                                columnName, sessionId, json.Length);
                        }

                        entity[columnName] = json;
                    }
                    catch (Exception evtEx)
                    {
                        _logger.LogDebug(evtEx, "DeviceSnapshot: error processing event type {EventType}", evt.EventType);
                    }
                }

                await tableClient.UpsertEntityAsync(entity);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to upsert DeviceSnapshot for session {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// The tenant domains of the Autopilot profiles in a tenant's DeviceSnapshot partition — see ISessionRepository.
        /// The partition key is the tenant id the agent request carried, lowercase.
        /// </summary>
        public async Task<(IReadOnlyList<string> Domains, int RecordsRead, bool Capped)> GetAutopilotProfileTenantDomainsAsync(
            string tenantId, int maxRecords, CancellationToken ct = default)
        {
            SecurityValidator.EnsureValidGuid(tenantId, nameof(tenantId));
            if (maxRecords < 1) throw new ArgumentOutOfRangeException(nameof(maxRecords));

            const string column = "Props_" + Constants.EventTypes.AutopilotProfile;
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.DeviceSnapshot);
            var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var read = 0;
            await foreach (var row in tableClient.QueryAsync<TableEntity>(
                filter: $"PartitionKey eq '{tenantId.ToLowerInvariant()}'", select: new[] { column }, cancellationToken: ct)
                .ConfigureAwait(false))
            {
                if (read == maxRecords)
                    return (domains.ToList(), read, true);
                read++;
                if (AutopilotProfileTenantDomain.Read(row.GetString(column)) is { } domain)
                    domains.Add(domain);
            }
            return (domains.ToList(), read, false);
        }

        internal static bool? DetectHasSSD(Dictionary<string, object> data)
        {
            try
            {
                if (!data.TryGetValue("disks", out var disksObj) || disksObj == null) return null;
                if (disksObj is not System.Collections.IEnumerable diskList) return null;

                foreach (var disk in diskList)
                {
                    if (disk is not Dictionary<string, object> diskDict) continue;

                    if (diskDict.TryGetValue("mediaType", out var mt))
                    {
                        // The agent reports composite media types such as "NVMe SSD", so match on
                        // substring rather than equality (an exact compare missed every real disk).
                        var mtStr = mt?.ToString() ?? "";
                        if (mtStr.IndexOf("SSD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            mtStr.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                    }
                }
                return false;
            }
            catch
            {
                return null;
            }
        }

        // ===== CVE INDEX =====

        /// <summary>CVEs a software entry contributes to the index next to every known-exploited one.</summary>
        internal const int MaxIndexedCvesPerFinding = 5;

        /// <summary>
        /// Brings a session's CveIndex rows (PartitionKey = {tenantId}_{cveId}, RowKey = sessionId)
        /// in line with its report: rows for CVEs the report no longer names are deleted, the others
        /// written. A row that existed keeps its DetectedAt, so a later evaluation of an old session
        /// does not move it into today's window.
        /// <para>
        /// <paramref name="previousFindings"/> are the findings of the report this one replaces;
        /// they are what tells which rows exist, because the index cannot be read by session.
        /// One CVE commonly appears under several findings of the same report (e.g. one Remote
        /// Desktop CVE across 14 installed RD components), so occurrences are merged per CVE first.
        /// Writes go out with bounded parallelism (PK differs per CVE, so batch transactions are not
        /// an option). Per-entity failures are counted, not fatal — the index is a search aid, the
        /// report itself is stored separately.
        /// </para>
        /// </summary>
        public async Task ReplaceCveIndexEntriesAsync(
            string tenantId, string sessionId,
            List<Dictionary<string, object>>? findings,
            List<Dictionary<string, object>>? previousFindings)
        {
            try
            {
                var entities = BuildCveIndexEntities(tenantId, sessionId, findings ?? new List<Dictionary<string, object>>());
                var previousIds = new HashSet<string>(
                    BuildCveIndexEntities(tenantId, sessionId, previousFindings ?? new List<Dictionary<string, object>>(), mostUrgentOnly: false)
                        .Select(e => e.GetString("CveId")),
                    StringComparer.OrdinalIgnoreCase);
                if (entities.Count == 0 && previousIds.Count == 0) return;

                var currentIds = new HashSet<string>(entities.Select(e => e.GetString("CveId")), StringComparer.OrdinalIgnoreCase);
                var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.CveIndex);
                var failed = 0;

                await Parallel.ForEachAsync(
                    entities,
                    new ParallelOptions { MaxDegreeOfParallelism = 8 },
                    async (entity, ct) =>
                    {
                        try
                        {
                            if (previousIds.Contains(entity.GetString("CveId")))
                            {
                                var detectedAt = entity["DetectedAt"];
                                entity.Remove("DetectedAt");
                                try
                                {
                                    await tableClient.UpdateEntityAsync(entity, ETag.All, TableUpdateMode.Merge, ct);
                                    return;
                                }
                                catch (RequestFailedException ex) when (ex.Status == 404)
                                {
                                    // The earlier write of this row never landed.
                                    entity["DetectedAt"] = detectedAt;
                                }
                            }
                            await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failed);
                            _logger.LogWarning(ex, "Failed to write CveIndex entry {CveId} for session {SessionId}",
                                entity.GetString("CveId"), sessionId);
                        }
                    });

                foreach (var cveId in previousIds.Where(id => !currentIds.Contains(id)))
                {
                    try
                    {
                        await tableClient.DeleteEntityAsync($"{tenantId}_{cveId}", sessionId);
                    }
                    catch (RequestFailedException ex) when (ex.Status == 404)
                    {
                        // Already gone.
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        _logger.LogWarning(ex, "Failed to delete CveIndex entry {CveId} for session {SessionId}", cveId, sessionId);
                    }
                }

                if (failed > 0)
                    _logger.LogWarning("CveIndex update for session {SessionId}: {Failed} of {Total} entries failed",
                        sessionId, failed, entities.Count + previousIds.Count(id => !currentIds.Contains(id)));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update CveIndex entries for session {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// Collapses report findings to one entity per CVE. Merge rule: the occurrence with the
        /// highest CVSS score supplies score/severity/software name/product (ties keep report
        /// order), IsKev is OR-ed, OverallRisk is the highest risk level seen across occurrences.
        /// Product is the finding's CPE "vendor:product" (<see cref="Vulnerability.CpeName.ProductKeyOf"/>).
        /// <para>
        /// With <paramref name="mostUrgentOnly"/> a finding contributes its first
        /// <see cref="MaxIndexedCvesPerFinding"/> CVEs (the report lists them most urgent first) and
        /// every known-exploited one. One row per CVE and session for all of a browser's CVEs would
        /// outgrow what the fleet summary reads; known-exploited counts stay complete.
        /// </para>
        /// </summary>
        internal static List<TableEntity> BuildCveIndexEntities(
            string tenantId, string sessionId, List<Dictionary<string, object>> findings, bool mostUrgentOnly = true)
        {
            var byCve = new Dictionary<string, TableEntity>(StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;

            foreach (var finding in findings)
            {
                var softwareName = finding.TryGetValue("softwareName", out var sn) ? sn?.ToString() ?? "" : "";
                var product = Vulnerability.CpeName.ProductKeyOf(finding.TryGetValue("cpeUri", out var cu) ? cu?.ToString() : null);
                var overallRisk = finding.TryGetValue("riskLevel", out var rl) ? rl?.ToString() ?? "" : "";

                if (!finding.TryGetValue("vulnerabilities", out var vulnsObj) || vulnsObj == null) continue;
                if (vulnsObj is not System.Collections.IEnumerable vulnList) continue;

                var position = 0;
                foreach (var vulnObj in vulnList)
                {
                    if (vulnObj is not Dictionary<string, object> vuln) continue;

                    var cveId = vuln.TryGetValue("cveId", out var cid) ? cid?.ToString() : null;
                    if (string.IsNullOrEmpty(cveId)) continue;

                    var withinMostUrgent = position++ < MaxIndexedCvesPerFinding;
                    if (mostUrgentOnly && !withinMostUrgent && !(vuln.TryGetValue("isKev", out var kevFlag) && kevFlag is true)) continue;

                    double cvssScore = 0;
                    try { if (vuln.TryGetValue("cvssScore", out var cs) && cs != null) cvssScore = Convert.ToDouble(cs); } catch { }

                    var cvssSeverity = vuln.TryGetValue("cvssSeverity", out var csvs) ? csvs?.ToString() ?? "" : "";
                    var isKev = vuln.TryGetValue("isKev", out var ik) && ik is bool ikb && ikb;
                    double? epssScore = null;
                    try { if (vuln.TryGetValue("epssScore", out var es) && es != null) epssScore = Convert.ToDouble(es); } catch { }
                    var priority = vuln.TryGetValue("priority", out var pr) ? pr?.ToString() ?? "" : "";

                    if (byCve.TryGetValue(cveId, out var existing))
                    {
                        if (cvssScore > existing.GetDouble("CvssScore"))
                        {
                            existing["CvssScore"] = cvssScore;
                            existing["CvssSeverity"] = cvssSeverity;
                            existing["SoftwareName"] = softwareName;
                            existing["Product"] = product;
                        }
                        existing["IsKev"] = existing.GetBoolean("IsKev") == true || isKev;
                        if (epssScore.HasValue && epssScore.Value > (existing.GetDouble("EpssScore") ?? -1))
                            existing["EpssScore"] = epssScore.Value;
                        if (Vulnerability.CvePriority.Rank(priority) > Vulnerability.CvePriority.Rank(existing.GetString("Priority")))
                            existing["Priority"] = priority;
                        if (RiskRank(overallRisk) > RiskRank(existing.GetString("OverallRisk")))
                            existing["OverallRisk"] = overallRisk;
                        continue;
                    }

                    var entity = new TableEntity($"{tenantId}_{cveId}", sessionId)
                    {
                        ["SessionId"] = sessionId,
                        ["TenantId"] = tenantId,
                        ["CveId"] = cveId,
                        ["SoftwareName"] = softwareName,
                        ["Product"] = product,
                        ["CvssScore"] = cvssScore,
                        ["CvssSeverity"] = cvssSeverity,
                        ["IsKev"] = isKev,
                        ["Priority"] = priority,
                        ["OverallRisk"] = overallRisk,
                        ["DetectedAt"] = now,
                    };
                    // Nullable double: write only when scored so a legacy reader sees "absent",
                    // not a fake 0.0 that would sort as "least likely exploited".
                    if (epssScore.HasValue) entity["EpssScore"] = epssScore.Value;
                    byCve[cveId] = entity;
                }
            }

            return byCve.Values.ToList();
        }

        private static int RiskRank(string? risk) => risk?.ToLowerInvariant() switch
        {
            "critical" => 4,
            "high" => 3,
            "medium" => 2,
            "low" => 1,
            _ => 0,
        };

        // ===== SEARCH METHODS =====

        /// <summary>Typeahead only inspects sessions started within this many days (recent-window scan bound).</summary>
        private const int QuickSearchWindowDays = 90;

        /// <summary>Hard upper bound on index rows a single typeahead request may scan (cost backstop).</summary>
        private const int QuickSearchMaxScannedRows = 5000;

        /// <summary>
        /// Columns the typeahead scan projects: the three matched identity fields, Status + StartedAt
        /// for the result, RowKey for the SessionId fallback (<see cref="ExtractSessionIdFromIndexRowKey"/>)
        /// and PartitionKey (= tenant id) for the opt-out skip.
        /// internal so <c>QuickSearchProjectionEquivalenceTests</c> derives its keep-set from this
        /// array — dropping a column here immediately fails the equivalence test.
        /// </summary>
        internal static readonly string[] QuickSearchProjection =
            { "PartitionKey", "RowKey", "SessionId", "SerialNumber", "DeviceName", "Status", "StartedAt" };

        /// <summary>
        /// Lightweight typeahead search: matches SessionId, SerialNumber, or DeviceName.
        /// Supports exact contains match (priority) and fuzzy match (edit distance &lt;= 2).
        /// When tenantId is null, searches across all tenants (Global Admin).
        /// </summary>
        public async Task<List<QuickSearchResult>> QuickSearchSessionsAsync(
            string? tenantId, string query, int limit = 10, IReadOnlyCollection<string>? hiddenTenantIds = null)
        {
            var hidden = HiddenTenantSet(hiddenTenantIds);
            var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
            var exactResults = new List<QuickSearchResult>();
            var fuzzyResults = new List<QuickSearchResult>();
            var q = query.Trim();

            // Bound the scan so a single typeahead request cannot walk an ever-growing index:
            //   1. Recent-window bound — RowKey is the inverted-tick prefix (newest-first), so
            //      `RowKey lt '{cutoff}'` keeps the scan to sessions started within the window.
            //      Typeahead targets recent enrollments; older sessions are out of scope.
            //   2. Hard scanned-row cap — backstop for the fuzzy-only / no-match case, which
            //      otherwise reads every remaining row in the partition (or the whole table for
            //      global scope) because exact-over-fuzzy ordering forbids an early break.
            var windowBound = $"RowKey lt '{ComputeCutoffRowKeyPrefix(QuickSearchWindowDays)}'";
            string filter = !string.IsNullOrEmpty(tenantId)
                ? $"PartitionKey eq '{tenantId}' and {windowBound}"
                : windowBound;

            var scannedRows = 0;
            // Project to only the typeahead-matched fields (+ RowKey for the SessionId fallback at
            // ExtractSessionIdFromIndexRowKey). Avoids pulling the full ~40-column SessionsIndex
            // mirror for up to QuickSearchMaxScannedRows rows on every keystroke-driven request.
            await foreach (var entity in indexTableClient.QueryAsync<TableEntity>(
                filter: filter, select: QuickSearchProjection))
            {
                if (++scannedRows > QuickSearchMaxScannedRows)
                    break;
                if (hidden != null && hidden.Contains(entity.PartitionKey))
                    continue;

                var (sessionId, serial, deviceName) = ReadQuickSearchIdentity(entity);

                // Phase 1: exact substring match (highest priority)
                string? matchedField = null;
                if (sessionId.Contains(q, StringComparison.OrdinalIgnoreCase))
                    matchedField = "sessionId";
                else if (serial.Contains(q, StringComparison.OrdinalIgnoreCase))
                    matchedField = "serialNumber";
                else if (deviceName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    matchedField = "deviceName";

                if (matchedField != null)
                {
                    exactResults.Add(BuildQuickSearchResult(entity, sessionId, serial, deviceName, matchedField));
                    if (exactResults.Count >= limit) break;
                    continue;
                }

                // Phase 2: fuzzy match — only if we don't have enough exact results yet
                if (exactResults.Count + fuzzyResults.Count >= limit)
                    continue;

                if (FuzzyContains(serial, q, maxDistance: 2))
                    matchedField = "serialNumber";
                else if (FuzzyContains(deviceName, q, maxDistance: 2))
                    matchedField = "deviceName";

                if (matchedField != null)
                {
                    fuzzyResults.Add(BuildQuickSearchResult(entity, sessionId, serial, deviceName, matchedField));
                }
            }

            // Exact matches first, then fuzzy, capped to limit
            exactResults.AddRange(fuzzyResults);
            return exactResults.Count > limit ? exactResults.GetRange(0, limit) : exactResults;
        }

        /// <summary>
        /// Resolves the three identity fields a typeahead row matches on, applying the SessionId ->
        /// RowKey fallback. internal + static so <c>QuickSearchProjectionEquivalenceTests</c> can drive
        /// the exact production read against a full vs a projected row.
        /// </summary>
        internal static (string SessionId, string Serial, string DeviceName) ReadQuickSearchIdentity(TableEntity entity)
            => (entity.GetString("SessionId") ?? ExtractSessionIdFromIndexRowKey(entity.RowKey),
                entity.GetString("SerialNumber") ?? string.Empty,
                entity.GetString("DeviceName") ?? string.Empty);

        // internal (not private) so QuickSearchProjectionEquivalenceTests can pin that a row carrying
        // only QuickSearchProjection produces the same result (Status/StartedAt) as a full mirror row.
        internal QuickSearchResult BuildQuickSearchResult(
            TableEntity entity, string sessionId, string serial, string deviceName, string matchedField)
        {
            var statusString = entity.GetString("Status") ?? "InProgress";
            if (!Enum.TryParse<SessionStatus>(statusString, ignoreCase: true, out var status))
                status = SessionStatus.Unknown;

            return new QuickSearchResult
            {
                SessionId = sessionId,
                SerialNumber = serial,
                DeviceName = deviceName,
                Status = status,
                StartedAt = SafeGetDateTime(entity, "StartedAt") ?? DateTime.UtcNow,
                MatchedField = matchedField,
            };
        }

        /// <summary>
        /// Checks if any substring of <paramref name="haystack"/> of length <paramref name="needle"/>.Length
        /// is within edit distance <paramref name="maxDistance"/> of the needle (case-insensitive).
        /// Uses a sliding-window Levenshtein approach for efficiency.
        /// </summary>
        private static bool FuzzyContains(string haystack, string needle, int maxDistance)
        {
            if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle))
                return false;

            var h = haystack.ToLowerInvariant();
            var n = needle.ToLowerInvariant();
            var nLen = n.Length;

            if (nLen > h.Length + maxDistance)
                return false;

            // Classic Levenshtein with early-termination: compute full distance between needle
            // and every substring of haystack, but bail out once we find a match.
            // We use a single-row DP optimisation.
            var prev = new int[nLen + 1];
            var curr = new int[nLen + 1];

            for (int j = 0; j <= nLen; j++)
                prev[j] = j;

            for (int i = 1; i <= h.Length; i++)
            {
                curr[0] = 0; // Allow matching to start at any position in haystack
                var minInRow = int.MaxValue;

                for (int j = 1; j <= nLen; j++)
                {
                    var cost = h[i - 1] == n[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(
                        Math.Min(curr[j - 1] + 1, prev[j] + 1),
                        prev[j - 1] + cost);
                    minInRow = Math.Min(minInRow, curr[j]);
                }

                // If the best possible score in this row already exceeds threshold, this row contributes nothing
                // but we can't prune early because curr[0]=0 resets at each position.

                if (curr[nLen] <= maxDistance)
                    return true;

                (prev, curr) = (curr, prev);
            }

            return false;
        }

        /// <summary>
        /// Session search backing <c>/api/search/sessions</c> + <c>/api/global/search/sessions</c>:
        /// the DeviceSnapshot index for device-property filters, otherwise a SessionsIndex scan
        /// with OData push-down that fills the page (<see cref="FilledPageScan"/>). The two paths
        /// emit different continuations; the caller's filter fingerprint names the path, so a token
        /// from one path can't be replayed into the other.
        /// </summary>
        public async Task<RawPage<SessionSummary>> SearchSessionsPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation,
            IReadOnlyCollection<string> hiddenTenantIds)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));
            var hidden = HiddenTenantSet(hiddenTenantIds);
            return filter.HasDeviceSnapshotFilters
                ? await SearchSessionsByDeviceSnapshotPageAsync(tenantId, filter, pageSize, continuation, hidden)
                : await SearchSessionsByScanPageAsync(tenantId, filter, pageSize, continuation, hidden);
        }

        private static HashSet<string>? HiddenTenantSet(IReadOnlyCollection<string>? hiddenTenantIds)
            => hiddenTenantIds is { Count: > 0 }
                ? new HashSet<string>(hiddenTenantIds, StringComparer.OrdinalIgnoreCase)
                : null;

        /// <summary>Smallest batch of point reads a session join sends, so a run of dropped rows is not read one by one.</summary>
        private const int MinPointReadBatch = 10;

        /// <summary>
        /// Chunk selector of an index whose rows name a session (EventTypeIndex, CveIndex, DeviceSnapshot).
        /// <paramref name="candidate"/> decides from the index row alone and names the session to read; the
        /// sessions are read by point read in row order, in batches of the hits the page still takes, and
        /// <paramref name="accept"/> makes the page item from the row and its session or drops it. A session
        /// deleted since its index row was written has no row to read and drops out; a session the index
        /// names twice is read once per call.
        /// </summary>
        private ChunkSelector<T> SessionJoinSelector<T>(
            Func<TableEntity, (string TenantId, string SessionId)?> candidate,
            Func<TableEntity, SessionSummary, T?> accept) where T : class
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return async (rows, want) =>
            {
                var keys = new List<(int RowIndex, string TenantId, string SessionId)>();
                for (var i = 0; i < rows.Count; i++)
                {
                    if (candidate(rows[i]) is { } key && seen.Add(key.SessionId))
                        keys.Add((i, key.TenantId, key.SessionId));
                }

                var hits = new List<ScanHit<T>>();
                var next = 0;
                while (next < keys.Count && hits.Count < want)
                {
                    var batch = keys.GetRange(next, Math.Min(keys.Count - next, Math.Max(want - hits.Count, MinPointReadBatch)));
                    next += batch.Count;
                    var sessions = await PointReadSessionsAsync(batch.Select(k => (k.TenantId, k.SessionId)).ToList());
                    for (var j = 0; j < batch.Count && hits.Count < want; j++)
                    {
                        if (sessions[j] is not { } session) continue;
                        var item = accept(rows[batch[j].RowIndex], session);
                        if (item != null) hits.Add(new ScanHit<T>(batch[j].RowIndex, item));
                    }
                }
                return hits;
            };
        }

        private async Task<RawPage<SessionSummary>> SearchSessionsByScanPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation, HashSet<string>? hidden)
        {
            var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
            var query = SessionSearchQuery.Parse(filter.Q);

            var scan = await FilledPageScan.RunAsync(
                FilledPageScan.TableReader(indexTableClient, BuildSearchScanFilter(tenantId, filter)),
                FilledPageScan.PerRow<SessionSummary>(entity =>
                {
                    if (hidden != null && hidden.Contains(entity.PartitionKey)) return null;
                    var session = MapIndexEntityToSessionSummary(entity);
                    return MatchesScanClientFilters(session, filter, query) ? session : null;
                }),
                continuation,
                FilledPageScanOptions.ForList(pageSize, freeText: !query.IsEmpty));
            return scan.ToRawPage();
        }

        /// <summary>
        /// Literal-row variant of <see cref="SearchSessionsByScanPageAsync"/> backing
        /// <c>/api/raw/sessions</c>. Reuses the exact same OData push-down
        /// (<see cref="BuildSearchScanFilter"/>), residual client-side predicate
        /// (<see cref="MatchesScanClientFilters"/>) and page fill as the enriched scan path, but emits the raw
        /// <c>SessionsIndex</c> rows verbatim (every stored column) instead of mapped
        /// <see cref="SessionSummary"/> DTOs. The <see cref="MapIndexEntityToSessionSummary"/> call
        /// is used only to evaluate the keep/drop predicate — the DTO itself is discarded.
        /// </summary>
        public async Task<RawPage<IReadOnlyDictionary<string, object?>>> SearchSessionsRawPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation,
            IReadOnlyCollection<string> hiddenTenantIds)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));

            var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
            var query = SessionSearchQuery.Parse(filter.Q);
            var hidden = HiddenTenantSet(hiddenTenantIds);

            var scan = await FilledPageScan.RunAsync(
                FilledPageScan.TableReader(indexTableClient, BuildSearchScanFilter(tenantId, filter)),
                FilledPageScan.PerRow<IReadOnlyDictionary<string, object?>>(entity =>
                {
                    if (hidden != null && hidden.Contains(entity.PartitionKey)) return null;
                    var session = MapIndexEntityToSessionSummary(entity);
                    return MatchesScanClientFilters(session, filter, query) ? RawEntityProjection.ToDictionary(entity) : null;
                }),
                continuation,
                FilledPageScanOptions.ForList(pageSize, freeText: !query.IsEmpty));
            return scan.ToRawPage();
        }

        private async Task<RawPage<SessionSummary>> SearchSessionsByDeviceSnapshotPageAsync(
            string? tenantId, SessionSearchFilter filter, int pageSize, string? continuation, HashSet<string>? hidden)
        {
            var snapshotTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.DeviceSnapshot);
            var query = SessionSearchQuery.Parse(filter.Q);

            // DeviceSnapshot keys are (tenantId, sessionId) — the point-read key of the
            // Sessions row, so no per-session tenant lookup is ever needed.
            var scan = await FilledPageScan.RunAsync(
                FilledPageScan.TableReader(snapshotTableClient, BuildDeviceSnapshotTenantFilter(tenantId)),
                SessionJoinSelector<SessionSummary>(
                    entity =>
                    {
                        if (hidden != null && hidden.Contains(entity.PartitionKey)) return null;
                        var properties = ReconstructDeviceProperties(entity);
                        if (properties.Count == 0) return null;
                        if (!MatchesAllDeviceFilters(properties, filter.DeviceProperties!)) return null;
                        if (!Guid.TryParse(entity.PartitionKey, out _) || !Guid.TryParse(entity.RowKey, out _)) return null;
                        return (entity.PartitionKey, entity.RowKey);
                    },
                    (_, session) => MatchesBasicFilters(session, filter, query) ? session : null),
                continuation,
                FilledPageScanOptions.ForList(pageSize, freeText: !query.IsEmpty));
            return scan.ToRawPage();
        }

        // internal (not private) so the tests can pin what is pushed to OData.
        internal static string? BuildSearchScanFilter(string? tenantId, SessionSearchFilter filter)
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(tenantId))
                parts.Add($"PartitionKey eq '{ODataSanitizer.EscapeValue(tenantId)}'");
            AddStartWindowClauses(parts, filter.StartedAfter, filter.StartedBefore);
            if (!string.IsNullOrEmpty(filter.Status))
                parts.Add($"Status eq '{ODataSanitizer.EscapeValue(filter.Status)}'");
            // One device out of the whole fleet: left to the client check, a platform-wide search walked the index
            // row by row and came back empty with a cursor long before it met the device.
            if (!string.IsNullOrWhiteSpace(filter.SerialNumber))
                parts.Add(ExactOrUpperClause("SerialNumber", filter.SerialNumber));
            if (!string.IsNullOrEmpty(filter.Manufacturer))
                parts.Add(NamePrefixClause("Manufacturer", filter.Manufacturer));
            if (!string.IsNullOrEmpty(filter.Model))
                parts.Add(NamePrefixClause("Model", filter.Model));
            if (!string.IsNullOrEmpty(filter.EnrollmentType))
                parts.Add($"EnrollmentType eq '{ODataSanitizer.EscapeValue(filter.EnrollmentType)}'");
            if (!string.IsNullOrEmpty(filter.DeviceName))
                parts.Add(NamePrefixClause("DeviceName", filter.DeviceName));
            if (!string.IsNullOrEmpty(filter.OsBuild))
            {
                var safeBuild = ODataSanitizer.EscapeValue(filter.OsBuild);
                parts.Add($"OsBuild ge '{safeBuild}' and OsBuild lt '{safeBuild}~'");
            }
            // AgentVersion: exact match wins over prefix. Both push to OData so a
            // sparse subset (e.g. "all V2 enrollments" — typically <1% of sessions)
            // doesn't burn N round-trips of empty pages while the index walks past
            // the dense majority. Prefix uses the same `ge/lt {value}~` range
            // trick that DeviceName / OsBuild already use — '~' (0x7E) sorts after
            // every printable ASCII, so the upper bound captures every key starting
            // with the prefix.
            if (!string.IsNullOrEmpty(filter.AgentVersion))
            {
                parts.Add(AgentVersionClause(filter.AgentVersion));
            }
            else if (!string.IsNullOrEmpty(filter.AgentVersionPrefix))
            {
                var safe = ODataSanitizer.EscapeValue(filter.AgentVersionPrefix);
                parts.Add($"AgentVersion ge '{safe}' and AgentVersion lt '{safe}~'");
            }
            if (!string.IsNullOrEmpty(filter.ImeAgentVersion))
            {
                parts.Add($"ImeAgentVersion eq '{ODataSanitizer.EscapeValue(filter.ImeAgentVersion)}'");
            }
            else if (!string.IsNullOrEmpty(filter.ImeAgentVersionPrefix))
            {
                var safe = ODataSanitizer.EscapeValue(filter.ImeAgentVersionPrefix);
                parts.Add($"ImeAgentVersion ge '{safe}' and ImeAgentVersion lt '{safe}~'");
            }
            // RebootCount range pushed to OData (numeric, no quoting). "Machines with many
            // reboots" (RebootCountMin) is a sparse subset, so server-side filtering avoids
            // walking empty pages — same rationale as the AgentVersion prefix above. Legacy
            // index rows that predate the projected RebootCount column lack the property and
            // are excluded by the bound (they carry no reboot data, which is the intended result).
            if (filter.RebootCountMin.HasValue)
                parts.Add($"RebootCount ge {filter.RebootCountMin.Value}");
            if (filter.RebootCountMax.HasValue)
                parts.Add($"RebootCount le {filter.RebootCountMax.Value}");
            // ConnectionType exact match pushed to OData. Legacy index rows that predate
            // the projected column lack the property and are excluded by the eq (they
            // carry no connection data, which is the intended result).
            if (!string.IsNullOrEmpty(filter.ConnectionType))
                parts.Add($"ConnectionType eq '{ODataSanitizer.EscapeValue(filter.ConnectionType)}'");
            // DeviceEndpoint exact match pushed to OData. The registration stores the host of the
            // request, which Uri hands out in lower case, so the filter value is lowered to meet
            // it. Rows without the column are excluded by the eq.
            if (!string.IsNullOrWhiteSpace(filter.DeviceEndpoint))
                parts.Add($"DeviceEndpoint eq '{ODataSanitizer.EscapeValue(filter.DeviceEndpoint.Trim().ToLowerInvariant())}'");
            return parts.Count == 0 ? null : string.Join(" and ", parts);
        }

        /// <summary>
        /// The StartedAt window as a RowKey range, for an index whose key begins with the inverted ticks of
        /// StartedAt (SessionsIndex, EventTypeIndex; newest first): the store skips the rows outside the window
        /// instead of returning them for a client check to drop. One second wider on each side than the window, and
        /// at its end by <paramref name="keyLag"/> more; <see cref="StartedWithin"/> keeps the exact bounds.
        /// </summary>
        private static void AddStartWindowClauses(
            List<string> parts, DateTime? startedAfter, DateTime? startedBefore, TimeSpan keyLag = default)
        {
            if (startedAfter is { } after && after > DateTime.MinValue.AddSeconds(1))
                parts.Add($"RowKey lt '{RowKeyCodec.InvertedTicks(after.AddSeconds(-1))}'");
            if (startedBefore is { } before && before < DateTime.MaxValue.AddSeconds(-1) - keyLag)
                parts.Add($"RowKey ge '{RowKeyCodec.InvertedTicks(before.AddSeconds(1) + keyLag)}'");
        }

        /// <summary>
        /// How much later than its session's start an EventTypeIndex key can lie. The row keeps the start the session
        /// had when it was written; an event from before that start moves the session back afterwards (by up to
        /// <see cref="MaxStartedAtBackwardShift"/> each time) and rewrites its SessionsIndex row, not this one. A start
        /// never moves forward. Measured on 1,389 rows: 4 keys later, the most 2.3 hours, none earlier.
        /// A property, not a field: static fields of the other parts of this class may not be set yet when one of
        /// this part is.
        /// </summary>
        private static TimeSpan EventIndexKeyLag => 3 * MaxStartedAtBackwardShift;

        /// <summary>True when the session started within the window, both bounds included.</summary>
        private static bool StartedWithin(SessionSummary session, DateTime? startedAfter, DateTime? startedBefore)
            => !(session.StartedAt < startedAfter) && !(session.StartedAt > startedBefore);

        /// <summary>
        /// The spellings a name prefix is looked up in: as given, in capitals, with a capital first letter. The
        /// store compares case-sensitively, and names stand there as the device reports them ("LENOVO",
        /// "Dell Inc.", "DESKTOP-…").
        /// </summary>
        internal static IReadOnlyList<string> NamePrefixSpellings(string prefix)
            => new[] { prefix, prefix.ToUpperInvariant(), char.ToUpperInvariant(prefix[0]) + prefix[1..] }
                .Distinct(StringComparer.Ordinal).ToList();

        private static string NamePrefixClause(string column, string prefix)
            => "(" + string.Join(" or ", NamePrefixSpellings(prefix).Select(spelling =>
            {
                var safe = ODataSanitizer.EscapeValue(spelling);
                return $"({column} ge '{safe}' and {column} lt '{safe}~')";
            })) + ")";

        private static bool MatchesNamePrefix(string? name, string prefix)
            => name != null && NamePrefixSpellings(prefix).Any(spelling => name.StartsWith(spelling, StringComparison.Ordinal));

        /// <summary>
        /// An agent version with its commit ("2.0.1520+4dfc34b…") matches exactly; without one it matches that
        /// version of any commit, which is how the version is written everywhere but in the stored column.
        /// ',' follows '+' in ASCII, so the range holds every "{version}+…" and no other version.
        /// </summary>
        private static string AgentVersionClause(string version)
        {
            var safe = ODataSanitizer.EscapeValue(version);
            return version.Contains('+')
                ? $"AgentVersion eq '{safe}'"
                : $"(AgentVersion eq '{safe}' or (AgentVersion ge '{safe}+' and AgentVersion lt '{safe},'))";
        }

        private static bool MatchesAgentVersion(string? stored, string version)
            => string.Equals(stored, version, StringComparison.OrdinalIgnoreCase)
                || (!version.Contains('+') && stored != null && stored.StartsWith(version + "+", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Client-side RebootCount range predicate. Applied on the search path that does NOT
        /// push the bound to OData (device-snapshot batch-get), and redundantly on the OData scan
        /// paths as a correctness backstop. Keeps a <c>deviceProperties + rebootCountMin</c> query
        /// from leaking sub-threshold sessions.
        /// </summary>
        internal static bool MatchesRebootCountBounds(SessionSummary session, SessionSearchFilter filter)
        {
            if (filter.RebootCountMin.HasValue && session.RebootCount < filter.RebootCountMin.Value) return false;
            if (filter.RebootCountMax.HasValue && session.RebootCount > filter.RebootCountMax.Value) return false;
            return true;
        }

        /// <summary>
        /// Client-side ConnectionType predicate — same backstop role as
        /// <see cref="MatchesRebootCountBounds"/>: applied on the search path that does NOT
        /// push the filter to OData (device-snapshot batch-get) and redundantly on the OData
        /// scan paths. Sessions without the projected column (null) never match a set filter.
        /// </summary>
        internal static bool MatchesConnectionType(SessionSummary session, SessionSearchFilter filter)
        {
            if (string.IsNullOrEmpty(filter.ConnectionType)) return true;
            return string.Equals(session.ConnectionType, filter.ConnectionType, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Client-side DeviceEndpoint predicate — same backstop role as
        /// <see cref="MatchesConnectionType"/>, on the scan paths and on the device-snapshot path.
        /// Sessions without a recorded address (null) never match a set filter.
        /// </summary>
        internal static bool MatchesDeviceEndpoint(SessionSummary session, SessionSearchFilter filter)
        {
            if (string.IsNullOrWhiteSpace(filter.DeviceEndpoint)) return true;
            return string.Equals(session.DeviceEndpoint, filter.DeviceEndpoint.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Serial-number predicate: the whole number, case and surrounding blanks ignored.</summary>
        private static bool MatchesSerialNumber(SessionSummary session, SessionSearchFilter filter)
            => string.IsNullOrWhiteSpace(filter.SerialNumber)
                || string.Equals(session.SerialNumber, filter.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Group-tag predicate, applied on every search path (never pushed down: an OData eq could
        /// not ignore case). Sessions without a recorded tag never match a set filter.
        /// </summary>
        internal static bool MatchesGroupTag(SessionSummary session, SessionSearchFilter filter)
        {
            if (string.IsNullOrWhiteSpace(filter.GroupTag)) return true;
            return string.Equals(session.AutopilotGroupTag?.Trim(), filter.GroupTag.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// In-memory twin of the column filters <see cref="BuildSearchScanFilter"/> pushes to OData,
        /// with the same (ordinal) semantics — for the device-snapshot path, whose rows come from
        /// point reads and never pass through that OData filter.
        /// </summary>
        internal static bool MatchesPushedDownColumns(SessionSummary session, SessionSearchFilter filter)
        {
            if (!string.IsNullOrEmpty(filter.Status) && session.Status.ToString() != filter.Status) return false;
            if (!string.IsNullOrEmpty(filter.Manufacturer) && !MatchesNamePrefix(session.Manufacturer, filter.Manufacturer)) return false;
            if (!string.IsNullOrEmpty(filter.Model) && !MatchesNamePrefix(session.Model, filter.Model)) return false;
            if (!string.IsNullOrEmpty(filter.EnrollmentType) && !string.Equals(session.EnrollmentType, filter.EnrollmentType, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrEmpty(filter.DeviceName) && !MatchesNamePrefix(session.DeviceName, filter.DeviceName)) return false;
            if (!string.IsNullOrEmpty(filter.OsBuild) && (session.OsBuild == null || !session.OsBuild.StartsWith(filter.OsBuild, StringComparison.Ordinal))) return false;
            return true;
        }

        /// <summary>
        /// Free-text predicate for the dashboard search box (<c>q=</c>): the search grammar
        /// (<see cref="SessionSearchQuery"/> — AND-ed terms, exclusions, phrases, field
        /// qualifiers) over EXACTLY the fields the web dashboard's client-side filter searches
        /// (minus its derived-only tokens: localized date string, "N min" duration, "blocked").
        /// The two sides share a case file — a field matched only server-side would be filtered
        /// back out by the client and read as a ghost result. Parses per call; the page paths
        /// parse once and use <see cref="MatchesScanClientFilters(SessionSummary, SessionSearchFilter, SessionSearchQuery)"/>.
        /// </summary>
        internal static bool MatchesFreeText(SessionSummary session, string? q)
            => SessionSearchQuery.Parse(q).Matches(session);

        // internal (not private) so the tests can pin which filters the scan paths apply.
        internal static bool MatchesScanClientFilters(SessionSummary session, SessionSearchFilter filter, SessionSearchQuery query)
        {
            if (!query.Matches(session)) return false;
            if (!MatchesSerialNumber(session, filter)) return false;
            if (filter.IsPreProvisioned.HasValue && session.IsPreProvisioned != filter.IsPreProvisioned.Value) return false;
            if (filter.IsHybridJoin.HasValue && session.IsHybridJoin != filter.IsHybridJoin.Value) return false;
            if (filter.IsSelfDeployingProfile.HasValue && session.IsSelfDeployingProfile != filter.IsSelfDeployingProfile.Value) return false;
            if (filter.IsCloudPc.HasValue && session.IsCloudPc != filter.IsCloudPc.Value) return false;
            if (!string.IsNullOrEmpty(filter.GeoCountry) &&
                !string.Equals(session.GeoCountry, filter.GeoCountry, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!StartedWithin(session, filter.StartedAfter, filter.StartedBefore)) return false;
            // RebootCount / ConnectionType / DeviceEndpoint are also pushed to OData in BuildSearchScanFilter;
            // these are defensive backstops so the bound holds even if that push-down is ever weakened.
            if (!MatchesRebootCountBounds(session, filter)) return false;
            if (!MatchesConnectionType(session, filter)) return false;
            if (!MatchesDeviceEndpoint(session, filter)) return false;
            if (!MatchesGroupTag(session, filter)) return false;
            // AgentVersion / ImeAgentVersion (exact + prefix) are pushed to OData
            // in BuildSearchScanFilter — the server has already filtered them out
            // before we see the page. No client-side check needed.
            return true;
        }

        /// <summary>
        /// Reconstructs a flat property dictionary from all Props_* JSON columns.
        /// Keys use "eventType.propertyName" convention (e.g. "tpm_status.specVersion").
        /// </summary>
        private static Dictionary<string, object> ReconstructDeviceProperties(TableEntity entity)
        {
            var properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            foreach (var key in entity.Keys)
            {
                if (!key.StartsWith("Props_", StringComparison.Ordinal)) continue;

                var eventType = key.Substring(6); // strip "Props_"
                var json = entity.GetString(key);
                if (string.IsNullOrEmpty(json)) continue;

                try
                {
                    var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(
                        json, _jsonDeserializeOptions);
                    if (data == null) continue;

                    foreach (var (propKey, propValue) in data)
                    {
                        if (propValue != null)
                            properties[$"{eventType}.{propKey}"] = propValue;
                    }
                }
                catch
                {
                    // Malformed JSON — skip this column
                }
            }

            return properties;
        }

        private static readonly System.Text.Json.JsonSerializerOptions _jsonDeserializeOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        /// <summary>
        /// Checks whether all filter expressions match against the property dictionary.
        /// Supports: exact string match, boolean match, numeric operators (>=, <=, >, <),
        /// and array substring search.
        /// </summary>
        private static bool MatchesAllDeviceFilters(
            Dictionary<string, object> properties,
            Dictionary<string, string> filters)
        {
            foreach (var (filterKey, filterValue) in filters)
            {
                if (!properties.TryGetValue(filterKey, out var actual) || actual == null)
                    return false;

                if (!MatchesDevicePropertyFilter(actual, filterValue))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Matches a single property value against a filter expression.
        /// Filter syntax:
        ///   ">=8"  → numeric greater-than-or-equal
        ///   "<=5"  → numeric less-than-or-equal
        ///   ">8"   → numeric greater-than
        ///   "<5"   → numeric less-than
        ///   "ARM*" → case-insensitive prefix match (trailing wildcard)
        ///   "True"/"False" → boolean match
        ///   anything else → case-insensitive string equality
        /// For array values: checks if filterValue appears as substring in any element.
        /// </summary>
        internal static bool MatchesDevicePropertyFilter(object actual, string filterValue)
        {
            var actualStr = ConvertToString(actual);

            // Handle array values: check if filter matches any element
            if (actual is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var element in je.EnumerateArray())
                {
                    var elemStr = element.ToString();
                    if (elemStr != null && elemStr.Contains(filterValue, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }

            // Trailing-wildcard prefix match, e.g. "ARM*" matches "ARM" and "ARM64".
            // Only a single trailing '*' is treated as a wildcard; embedded '*' are literal.
            if (filterValue.Length > 1 && filterValue.EndsWith("*") &&
                !filterValue.AsSpan(0, filterValue.Length - 1).Contains('*'))
            {
                var prefix = filterValue.Substring(0, filterValue.Length - 1);
                return actualStr.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }

            // Numeric range operators
            if (filterValue.StartsWith(">=") && double.TryParse(filterValue.AsSpan(2), out var geVal))
                return double.TryParse(actualStr, out var av1) && av1 >= geVal;
            if (filterValue.StartsWith("<=") && double.TryParse(filterValue.AsSpan(2), out var leVal))
                return double.TryParse(actualStr, out var av2) && av2 <= leVal;
            if (filterValue.StartsWith(">") && !filterValue.StartsWith(">=") && double.TryParse(filterValue.AsSpan(1), out var gtVal))
                return double.TryParse(actualStr, out var av3) && av3 > gtVal;
            if (filterValue.StartsWith("<") && !filterValue.StartsWith("<=") && double.TryParse(filterValue.AsSpan(1), out var ltVal))
                return double.TryParse(actualStr, out var av4) && av4 < ltVal;

            // Default: case-insensitive string equality (covers booleans too)
            return string.Equals(actualStr, filterValue, StringComparison.OrdinalIgnoreCase);
        }

        private static string ConvertToString(object value)
        {
            if (value is System.Text.Json.JsonElement jsonEl)
            {
                return jsonEl.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => jsonEl.GetString() ?? "",
                    System.Text.Json.JsonValueKind.True => "True",
                    System.Text.Json.JsonValueKind.False => "False",
                    System.Text.Json.JsonValueKind.Number => jsonEl.GetRawText(),
                    _ => jsonEl.ToString()
                };
            }
            return value?.ToString() ?? "";
        }

        /// <summary>
        /// The device-snapshot path's filter over a point-read session: every column filter the scan
        /// path applies, pushed-down ones included, so both paths answer a filter the same way.
        /// </summary>
        // internal static (not private) so the tests can pin which filters this path applies.
        internal static bool MatchesBasicFilters(SessionSummary s, SessionSearchFilter filter, SessionSearchQuery query)
        {
            if (!MatchesPushedDownColumns(s, filter)) return false;
            if (!MatchesGroupTag(s, filter)) return false;
            if (!MatchesSerialNumber(s, filter)) return false;
            if (filter.IsPreProvisioned.HasValue && s.IsPreProvisioned != filter.IsPreProvisioned.Value) return false;
            if (filter.IsHybridJoin.HasValue && s.IsHybridJoin != filter.IsHybridJoin.Value) return false;
            if (filter.IsSelfDeployingProfile.HasValue && s.IsSelfDeployingProfile != filter.IsSelfDeployingProfile.Value) return false;
            if (filter.IsCloudPc.HasValue && s.IsCloudPc != filter.IsCloudPc.Value) return false;
            if (!string.IsNullOrEmpty(filter.GeoCountry) &&
                !string.Equals(s.GeoCountry, filter.GeoCountry, StringComparison.OrdinalIgnoreCase)) return false;
            if (!StartedWithin(s, filter.StartedAfter, filter.StartedBefore)) return false;
            if (!string.IsNullOrEmpty(filter.AgentVersion) && !MatchesAgentVersion(s.AgentVersion, filter.AgentVersion)) return false;
            if (!string.IsNullOrEmpty(filter.ImeAgentVersion) &&
                !string.Equals(s.ImeAgentVersion, filter.ImeAgentVersion, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(filter.AgentVersion)
                && !string.IsNullOrEmpty(filter.AgentVersionPrefix)
                && (s.AgentVersion == null
                    || !s.AgentVersion.StartsWith(filter.AgentVersionPrefix!, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (string.IsNullOrEmpty(filter.ImeAgentVersion)
                && !string.IsNullOrEmpty(filter.ImeAgentVersionPrefix)
                && (s.ImeAgentVersion == null
                    || !s.ImeAgentVersion.StartsWith(filter.ImeAgentVersionPrefix!, StringComparison.OrdinalIgnoreCase)))
                return false;
            // Device-snapshot path has no RebootCount/ConnectionType/DeviceEndpoint OData
            // push-down — enforce them here so a deviceProperties query combined with one of
            // them can't return non-matching sessions.
            if (!MatchesRebootCountBounds(s, filter)) return false;
            if (!MatchesConnectionType(s, filter)) return false;
            if (!MatchesDeviceEndpoint(s, filter)) return false;
            if (!query.Matches(s)) return false;
            return true;
        }

        /// <summary>
        /// The EventTypeIndex walk behind <c>/api/search/sessions-by-event</c>: index rows of the type, then the
        /// session summaries by POINT READ on the Sessions table using the tenant the index row itself carries,
        /// filled to <paramref name="pageSize"/> sessions (<see cref="FilledPageScan"/>). Rows of
        /// <paramref name="hiddenTenantIds"/> are skipped before any read. <paramref name="startedAfter"/> and
        /// <paramref name="startedBefore"/> bound the session's start; across tenants such a window is read tenant
        /// by tenant (<see cref="SearchSessionsByEventAcrossTenantsAsync"/>).
        /// </summary>
        public async Task<RawPage<SessionSummary>> SearchSessionsByEventPageAsync(
            string? tenantId, string eventType, DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));
            if (string.IsNullOrEmpty(eventType)) throw new ArgumentException("eventType is required", nameof(eventType));

            var hidden = HiddenTenantSet(hiddenTenantIds);
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.EventTypeIndex);
            if (SearchSessionsByEventPagination.MergesTenants(tenantId, startedAfter, startedBefore))
                return await SearchSessionsByEventAcrossTenantsAsync(tableClient, eventType, startedAfter, startedBefore, pageSize, continuation, hidden);

            var parts = new List<string> { BuildEventTypeIndexFilter(tenantId, eventType, minSeverity: null, writtenAfterUtc: null) };
            AddStartWindowClauses(parts, startedAfter, startedBefore, EventIndexKeyLag);
            var scan = await FilledPageScan.RunAsync(
                FilledPageScan.TableReader(tableClient, string.Join(" and ", parts)),
                SessionJoinSelector<SessionSummary>(
                    entity => ReadEventTypeIndexKey(entity, eventType) is { } key && (hidden == null || !hidden.Contains(key.TenantId))
                        ? key
                        : null,
                    (_, session) => StartedWithin(session, startedAfter, startedBefore) ? session : null),
                continuation,
                FilledPageScanOptions.ForList(pageSize, freeText: false));
            return scan.ToRawPage();
        }

        /// <summary>
        /// The platform-wide event search inside a start window, newest session first. The index is partitioned by
        /// tenant and type, so a window without a tenant would make the store walk the whole table for a few rows;
        /// instead each enrolled tenant's own partition is asked for the RowKey range and the answers are merged
        /// (<see cref="PerPartitionFanOutMerge"/>, whose watermark is the continuation). A row that does not become
        /// a session (deleted, or a start outside the window) leaves a gap that the next round fills.
        /// </summary>
        private async Task<RawPage<SessionSummary>> SearchSessionsByEventAcrossTenantsAsync(
            TableClient tableClient, string eventType, DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation, HashSet<string>? hidden)
        {
            var partitions = (await GetEnrolledTenantIdsCachedAsync())
                .Where(id => hidden == null || !hidden.Contains(id))
                .Select(id => $"{id}_{eventType}")
                .ToList();

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var sessions = new List<SessionSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var token = continuation;
            var (examined, rounds) = (0, 0);
            do
            {
                var page = await PerPartitionFanOutMerge.FetchPageAsync<TableEntity>(
                    partitions, pageSize - sessions.Count, token,
                    async (partition, bound, limit, ct) =>
                    {
                        var parts = new List<string> { $"PartitionKey eq '{ODataSanitizer.EscapeValue(partition)}'" };
                        AddStartWindowClauses(parts, startedAfter, startedBefore, EventIndexKeyLag);
                        if (bound != null) parts.Add(bound.ToODataClause());

                        var rows = new List<(string RowKey, TableEntity Item)>();
                        await foreach (var entity in tableClient.QueryAsync<TableEntity>(
                            filter: string.Join(" and ", parts), maxPerPage: AzureTablesPaginator.ServerPageSize(limit), cancellationToken: ct))
                        {
                            rows.Add((entity.RowKey, entity));
                            if (rows.Count >= limit) break;
                        }
                        return rows;
                    });
                rounds++;
                examined += page.Items.Count;

                var keys = page.Items
                    .Select(entity => ReadEventTypeIndexKey(entity, eventType))
                    .OfType<(string TenantId, string SessionId)>()
                    .Where(key => seen.Add(key.SessionId))
                    .ToList();
                foreach (var session in await PointReadSessionsAsync(keys))
                {
                    if (session != null && StartedWithin(session, startedAfter, startedBefore)) sessions.Add(session);
                }
                token = page.NextRawToken;
            }
            while (token != null && sessions.Count < pageSize && clock.Elapsed < FilledPageScanOptions.ListBudget);

            var partial = token != null && sessions.Count < pageSize;
            return new RawPage<SessionSummary>(
                sessions, token, partial, new ScanStats(examined, rounds, clock.ElapsedMilliseconds, partial ? "time" : null));
        }

        /// <inheritdoc cref="ISessionRepository.GetEventTypeIndexPageAsync"/>
        public async Task<RawPage<EventTypeIndexEntry>> GetEventTypeIndexPageAsync(
            string? tenantId, string eventType, string? source, string? severity,
            DateTime? writtenAfterUtc, int pageSize, string? continuation)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));
            if (string.IsNullOrEmpty(eventType)) throw new ArgumentException("eventType is required", nameof(eventType));

            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.EventTypeIndex);

            int? minSeverity = null;
            if (!string.IsNullOrEmpty(severity) &&
                Enum.TryParse<AutopilotMonitor.Shared.Models.EventSeverity>(severity, ignoreCase: true, out var parsedSeverity))
            {
                minSeverity = (int)parsedSeverity;
            }

            var (entities, nextRawToken) = await AzureTablesPaginator.FetchPageAsync<TableEntity>(
                client: tableClient,
                filter: BuildEventTypeIndexFilter(tenantId, eventType, minSeverity, writtenAfterUtc),
                pageSize: pageSize,
                continuation: continuation);

            var entries = new List<EventTypeIndexEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entity in entities)
            {
                if (!string.IsNullOrEmpty(source))
                {
                    var sources = entity.GetString("Sources") ?? string.Empty;
                    if (!sources.Contains(source, StringComparison.OrdinalIgnoreCase)) continue;
                }

                if (ReadEventTypeIndexKey(entity, eventType) is not { } key) continue;
                if (!seen.Add(key.SessionId)) continue;
                entries.Add(new EventTypeIndexEntry(key.TenantId, key.SessionId));
            }

            return new RawPage<EventTypeIndexEntry>(entries, nextRawToken);
        }

        /// <summary>
        /// The OData filter of an EventTypeIndex read: one type, in one tenant or across tenants, optionally
        /// from a severity up and written after a time.
        /// </summary>
        private static string BuildEventTypeIndexFilter(string? tenantId, string eventType, int? minSeverity, DateTime? writtenAfterUtc)
        {
            // Tenant-scoped: partition-targeted query (PK exact match).
            // Cross-tenant: server-side filter on the EventType column. The
            // PartitionKey shape is `{tenantId}_{eventType}` and tenantIds may
            // contain dashes but never underscores, while eventType itself may
            // contain underscores (e.g. `app_install_failed`) — so the previous
            // PK-suffix split via LastIndexOf('_') silently filtered out every
            // multi-underscore event type. Filtering on the EventType column
            // avoids that ambiguity entirely.
            string oDataFilter;
            if (!string.IsNullOrEmpty(tenantId))
                oDataFilter = $"PartitionKey eq '{ODataSanitizer.EscapeValue(tenantId)}_{ODataSanitizer.EscapeValue(eventType)}'";
            else
                oDataFilter = $"EventType eq '{ODataSanitizer.EscapeValue(eventType)}'";
            if (minSeverity.HasValue)
                oDataFilter += $" and MaxSeverity ge {minSeverity.Value}";

            // Write-time pre-filter: the index row is (re)written by the same ingest call that
            // stores the session's events of this type, so its system Timestamp is never older
            // than the newest such event's receive time (minus request-internal ordering). A
            // caller asking for events after T passes T minus the ingest future-clamp slack and
            // skips every session whose last write predates the window — server-side, before
            // any fan-out. Rows that pass are candidates only; the event-time filter stays exact.
            if (writtenAfterUtc.HasValue)
            {
                var utc = writtenAfterUtc.Value.Kind == DateTimeKind.Local
                    ? writtenAfterUtc.Value.ToUniversalTime()
                    : DateTime.SpecifyKind(writtenAfterUtc.Value, DateTimeKind.Utc);
                oDataFilter += $" and Timestamp ge datetime'{utc:o}'";
            }
            return oDataFilter;
        }

        /// <summary>The tenant and session an EventTypeIndex row names; null for a row without a plausible pair.</summary>
        private static (string TenantId, string SessionId)? ReadEventTypeIndexKey(TableEntity entity, string eventType)
        {
            var sessionId = entity.GetString("SessionId");
            if (string.IsNullOrEmpty(sessionId) || !Guid.TryParse(sessionId, out _)) return null;

            // Column first, PartitionKey suffix for rows that predate the column. A row
            // without a plausible tenant is skipped (would only throw in the point read).
            var rowTenantId = IndexRowKeys.ResolveTenantId(entity.PartitionKey, eventType, entity.GetString("TenantId"));
            if (string.IsNullOrEmpty(rowTenantId) || !Guid.TryParse(rowTenantId, out _)) return null;
            return (rowTenantId!, sessionId);
        }

        /// <summary>
        /// Point-read batch on the Sessions table for callers that already know each
        /// session's tenant — every session index row (EventTypeIndex, CveIndex,
        /// DeviceSnapshot) carries it, so there is never a reason to scan SessionsIndex per
        /// session. Bounded concurrency; the result is aligned with <paramref name="keys"/>, null
        /// for a missing row (404) and for any other per-row failure, which is logged, so one bad
        /// row cannot fail the page.
        /// </summary>
        private async Task<SessionSummary?[]> PointReadSessionsAsync(IReadOnlyList<(string TenantId, string SessionId)> keys)
        {
            var sessionsTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.Sessions);
            using var semaphore = new System.Threading.SemaphoreSlim(20, 20);

            var tasks = keys.Select(async key =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var response = await sessionsTableClient.GetEntityAsync<TableEntity>(key.TenantId, key.SessionId);
                    return MapToSessionSummary(response.Value);
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Point read of session {SessionId} failed; the session is left off the page", key.SessionId);
                    return null;
                }
                finally
                {
                    semaphore.Release();
                }
            });

            return await Task.WhenAll(tasks);
        }

        /// <summary>
        /// Sessions whose inventory reported a CVE, with the CVE's exposure on each as its CveIndex
        /// row recorded it. Walks the CveIndex page by page so callers can drain every device
        /// affected by a CVE. <paramref name="startedAfter"/> and <paramref name="startedBefore"/> bound the
        /// session's start.
        /// </summary>
        public async Task<RawPage<CveSessionHit>> SearchSessionsByCvePageAsync(
            string? tenantId, string cveId, double? minCvssScore, string? overallRisk,
            DateTime? startedAfter, DateTime? startedBefore,
            int pageSize, string? continuation, IReadOnlyCollection<string> hiddenTenantIds)
        {
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));

            var hidden = HiddenTenantSet(hiddenTenantIds);
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.CveIndex);

            // A session deleted since its index row was written has no row to join: it drops out.
            var scan = await FilledPageScan.RunAsync(
                FilledPageScan.TableReader(tableClient, BuildCveIndexSearchFilter(tenantId, cveId, startedAfter)),
                SessionJoinSelector<CveSessionHit>(
                    entity =>
                    {
                        if (minCvssScore.HasValue)
                        {
                            var score = entity.GetDouble("CvssScore");
                            if (score == null || score < minCvssScore.Value) return null;
                        }
                        if (!string.IsNullOrEmpty(overallRisk))
                        {
                            var risk = entity.GetString("OverallRisk");
                            if (!string.Equals(risk, overallRisk, StringComparison.OrdinalIgnoreCase)) return null;
                        }

                        var sessionId = entity.GetString("SessionId") ?? entity.RowKey;
                        if (string.IsNullOrEmpty(sessionId) || !Guid.TryParse(sessionId, out _)) return null;
                        // Tenant from the row itself (column, else the `{tenantId}_{cveId}` PartitionKey) —
                        // never from a SessionsIndex scan per session.
                        var rowTenantId = IndexRowKeys.ResolveTenantId(entity.PartitionKey, cveId, entity.GetString("TenantId"));
                        if (string.IsNullOrEmpty(rowTenantId) || !Guid.TryParse(rowTenantId, out _)) return null;
                        if (hidden != null && hidden.Contains(rowTenantId)) return null;
                        return (rowTenantId!, sessionId);
                    },
                    (entity, session) => StartedWithin(session, startedAfter, startedBefore)
                        ? new CveSessionHit(session, ToCveSessionExposure(entity))
                        : null),
                continuation,
                FilledPageScanOptions.ForList(pageSize, freeText: false));
            return scan.ToRawPage();
        }

        /// <summary>
        /// The <c>cve</c> key of a sessions-by-cve row from the CveIndex row the writer
        /// (<see cref="BuildCveIndexEntities"/>) stored. An empty or missing column stays null so
        /// the wire leaves the key out instead of showing an empty string.
        /// </summary>
        internal static CveSessionExposure ToCveSessionExposure(TableEntity entity) => new()
        {
            SoftwareName = NullIfEmpty(entity.GetString("SoftwareName")),
            Product = NullIfEmpty(entity.GetString("Product")),
            CvssScore = entity.GetDouble("CvssScore") ?? 0,
            CvssSeverity = NullIfEmpty(entity.GetString("CvssSeverity")),
            IsKev = entity.GetBoolean("IsKev") ?? false,
            EpssScore = entity.GetDouble("EpssScore"),
            Priority = NullIfEmpty(entity.GetString("Priority")),
            OverallRisk = NullIfEmpty(entity.GetString("OverallRisk")),
            DetectedAt = entity.GetDateTime("DetectedAt"),
        };

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

        /// <summary>
        /// Builds the CveIndex OData filter for the per-CVE session search.
        /// CveIndex PartitionKey is <c>{tenantId}_{cveId}</c>.
        /// <list type="bullet">
        /// <item>Tenant-scoped: exact PK match — partition-targeted, cheap.</item>
        /// <item>Cross-tenant (tenantId null): the PK begins with the tenant GUID,
        /// NOT the cveId, so a PK range on the cveId matches nothing. We filter on
        /// the <c>CveId</c> property instead — a server-side scan across partitions,
        /// the same shape <see cref="ScanCveIndexAsync"/> uses for fleet aggregation.</item>
        /// </list>
        /// Exposed internal for regression testing (the old PK-range form silently
        /// returned 0 cross-tenant results — see SearchSessionsByCveFilterTests).
        /// <para>
        /// <paramref name="startedAfter"/> becomes a floor on the detection time, which the store can apply: a
        /// CVE is found on a session after it started. The floor lies <see cref="CveDetectionSlack"/> earlier, as
        /// the start is the device's clock and the detection the server's; the exact bound is checked on the session.
        /// </para>
        /// </summary>
        internal static string BuildCveIndexSearchFilter(string? tenantId, string cveId, DateTime? startedAfter = null)
        {
            var safeCveId = ODataSanitizer.EscapeValue(cveId);
            var filter = string.IsNullOrEmpty(tenantId)
                ? $"CveId eq '{safeCveId}'"
                : $"PartitionKey eq '{ODataSanitizer.EscapeValue(tenantId)}_{safeCveId}'";
            return startedAfter is { } after && after > DateTime.MinValue + CveDetectionSlack
                ? $"{filter} and DetectedAt ge datetime'{(after - CveDetectionSlack).ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}'"
                : filter;
        }

        private static readonly TimeSpan CveDetectionSlack = TimeSpan.FromDays(1);

        /// <summary>
        /// Scans the CveIndex for fleet-wide vulnerability aggregation. Tenant-scoped
        /// uses a partition-prefix range (`{tenantId}_` .. `{tenantId}_~`) so Azure
        /// targets only that tenant's CVE partitions; cross-tenant (tenantId null) is
        /// a bounded full-table scan — each row carries TenantId + CveId, so the
        /// aggregate is correct without the loose suffix-range the per-CVE search
        /// has to use. Reads at most <paramref name="maxRows"/> rows detected since
        /// <paramref name="detectedSinceUtc"/> and reports whether the cap was hit so the caller
        /// can flag partial results.
        /// </summary>
        public async Task<(IReadOnlyList<CveExposureEntry> Rows, bool Truncated)> ScanCveIndexAsync(
            string? tenantId, int maxRows, DateTime? detectedSinceUtc = null, CancellationToken ct = default)
        {
            if (maxRows < 1) maxRows = 1;
            var tableClient = _tableServiceClient.GetTableClient(Constants.TableNames.CveIndex);

            string? filter = null;
            if (!string.IsNullOrEmpty(tenantId))
            {
                var safe = ODataSanitizer.EscapeValue(tenantId);
                filter = $"PartitionKey ge '{safe}_' and PartitionKey lt '{safe}_~'";
            }

            // The window is applied by the table, not after the read: the row cap would otherwise
            // be spent on rows outside it. Every row has carried DetectedAt since the table exists.
            if (detectedSinceUtc.HasValue)
            {
                var since = $"DetectedAt ge datetime'{detectedSinceUtc.Value.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}'";
                filter = filter == null ? since : $"({filter}) and {since}";
            }

            var select = new[]
            {
                "SessionId", "TenantId", "CveId", "SoftwareName", "Product",
                "CvssScore", "CvssSeverity", "IsKev", "EpssScore", "Priority", "OverallRisk", "DetectedAt",
            };

            var rows = new List<CveExposureEntry>(Math.Min(maxRows, 2048));
            var truncated = false;
            await foreach (var e in tableClient.QueryAsync<TableEntity>(
                filter: filter, maxPerPage: 1000, select: select, cancellationToken: ct))
            {
                if (rows.Count >= maxRows) { truncated = true; break; }

                // TenantId column is always written, but fall back to the partition
                // key prefix (`{tenantId}_{cveId}`) for any legacy row missing it.
                var tid = e.GetString("TenantId");
                if (string.IsNullOrEmpty(tid))
                {
                    var us = e.PartitionKey.IndexOf('_');
                    tid = us > 0 ? e.PartitionKey.Substring(0, us) : string.Empty;
                }

                rows.Add(new CveExposureEntry
                {
                    TenantId = tid ?? string.Empty,
                    CveId = e.GetString("CveId") ?? string.Empty,
                    SessionId = e.GetString("SessionId") ?? e.RowKey,
                    SoftwareName = e.GetString("SoftwareName") ?? string.Empty,
                    Product = e.GetString("Product") ?? string.Empty,
                    CvssScore = e.GetDouble("CvssScore") ?? 0,
                    CvssSeverity = e.GetString("CvssSeverity") ?? string.Empty,
                    IsKev = e.GetBoolean("IsKev") ?? false,
                    EpssScore = e.GetDouble("EpssScore"),
                    Priority = e.GetString("Priority") ?? string.Empty,
                    OverallRisk = e.GetString("OverallRisk") ?? string.Empty,
                    DetectedAt = e.GetDateTime("DetectedAt"),
                });
            }

            return (rows, truncated);
        }

        /// <summary>
        /// Returns aggregated session metrics grouped by tenant, filtered to the last <paramref name="days"/> days.
        /// Leverages the SessionsIndex inverted-tick RowKey ordering for an efficient server-side range scan.
        /// </summary>
        /// <summary>
        /// Columns the status tally consumes: PartitionKey (grouping) + Status. internal so
        /// <c>MetricsSummaryProjectionEquivalenceTests</c> derives its keep-set from this array.
        /// </summary>
        internal static readonly string[] MetricsSummaryProjection = { "PartitionKey", "Status" };

        /// <summary>
        /// Tally one SessionsIndex row into its tenant's status buckets. Reads ONLY the two
        /// projected columns (PartitionKey + Status), so a projected row must produce identical
        /// buckets to a full mirror row — pinned by <c>MetricsSummaryProjectionEquivalenceTests</c>.
        /// </summary>
        internal static void TallyMetricsSummaryRow(Dictionary<string, SessionStatusBuckets> groups, TableEntity entity)
        {
            var pk = entity.PartitionKey;
            var statusStr = entity.GetString("Status") ?? "InProgress";
            groups.TryGetValue(pk, out var g);
            groups[pk] = g.Add(statusStr);
        }

        /// <summary>
        /// SessionsIndex filter for the metrics summary: date-window bound plus optional single-tenant
        /// scope. <paramref name="tenantId"/> may originate from the HTTP query string, so it is
        /// escaped — a quote in the value must never alter the filter grammar.
        /// </summary>
        internal static string BuildMetricsSummaryFilter(string? tenantId, string cutoffRowKeyPrefix)
        {
            var filterParts = new List<string> { $"RowKey lt '{cutoffRowKeyPrefix}'" };
            if (!string.IsNullOrEmpty(tenantId))
                filterParts.Add($"PartitionKey eq '{ODataSanitizer.EscapeValue(tenantId)}'");
            return string.Join(" and ", filterParts);
        }

        /// <summary>
        /// DeviceSnapshot filter for the device-property search path: optional single-tenant scope.
        /// Escaped for the same reason as <see cref="BuildMetricsSummaryFilter"/>.
        /// </summary>
        internal static string? BuildDeviceSnapshotTenantFilter(string? tenantId)
            => string.IsNullOrEmpty(tenantId) ? null : $"PartitionKey eq '{ODataSanitizer.EscapeValue(tenantId)}'";

        public async Task<List<MetricsSummaryTenantItem>> GetMetricsSummaryAsync(string? tenantId, int days = 30)
        {
            // Clamp to a sane range so callers can't accidentally trigger an unbounded scan.
            if (days < 1) days = 1;
            if (days > 365) days = 365;

            var indexTableClient = _tableServiceClient.GetTableClient(Constants.TableNames.SessionsIndex);
            var cutoffRowKeyPrefix = ComputeCutoffRowKeyPrefix(days);

            var oDataFilter = BuildMetricsSummaryFilter(tenantId, cutoffRowKeyPrefix);

            // Tally every status into its own bucket so the buckets always reconcile to total
            // (SessionStatusBuckets enforces this by construction — Pending/Stalled/Unknown no
            // longer vanish from the summary). See SessionStatusBuckets in MetricsMath.cs.
            var groups = new Dictionary<string, SessionStatusBuckets>(StringComparer.OrdinalIgnoreCase);

            // Project to the two columns the tally consumes. The SessionsIndex row is a full
            // ~40-column mirror (incl. the large FailureSnapshotJson), so reading it whole for a
            // status count multiplied transfer ~10-20x for nothing on this cross-partition scan.
            await foreach (var entity in indexTableClient.QueryAsync<TableEntity>(
                filter: oDataFilter, select: MetricsSummaryProjection))
            {
                TallyMetricsSummaryRow(groups, entity);
            }

            return groups.Select(kvp =>
            {
                var b = kvp.Value;
                // Honest failure rate: failed over the TERMINAL outcomes only (Succeeded + Failed).
                // Incomplete (unknown, non-failure) is deliberately excluded from the denominator, and
                // non-terminal states (InProgress/AwaitingUser/Pending/Stalled) never belonged in it.
                var terminal = b.Succeeded + b.Failed;
                return new MetricsSummaryTenantItem
                {
                    TenantId = kvp.Key,
                    TotalSessions = b.Total,
                    Succeeded = b.Succeeded,
                    Failed = b.Failed,
                    InProgress = b.InProgress,
                    Pending = b.Pending,
                    Stalled = b.Stalled,
                    AwaitingUser = b.AwaitingUser,
                    Incomplete = b.Incomplete,
                    Other = b.Other,
                    FailureRate = terminal > 0
                        ? Math.Round((double)b.Failed / terminal * 100, 1)
                        : 0.0,
                    WindowDays = days
                };
            }).ToList();
        }
    }
}
