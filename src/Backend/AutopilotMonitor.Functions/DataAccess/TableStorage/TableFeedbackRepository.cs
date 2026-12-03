using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table-storage implementation of <see cref="IFeedbackRepository"/>. Backed by the
    /// dedicated <c>Feedback</c> table. Survives tenant offboarding by design — feedback
    /// from offboarded tenants is the data we care about most.
    /// </summary>
    public class TableFeedbackRepository : IFeedbackRepository
    {
        private readonly TableClient _tableClient;
        private readonly ILogger<TableFeedbackRepository> _logger;

        public TableFeedbackRepository(TableStorageService storage, ILogger<TableFeedbackRepository> logger)
        {
            _tableClient = storage.GetTableClient(Constants.TableNames.Feedback);
            _logger = logger;
        }

        // ── In-App ─────────────────────────────────────────────────────────────

        public async Task<FeedbackEntry?> GetInAppFeedbackAsync(string upn)
        {
            try
            {
                var entity = await _tableClient.GetEntityAsync<TableEntity>(
                    FeedbackEntryType.InApp, upn.ToLowerInvariant());
                return MapInApp(entity.Value);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading in-app feedback for {Upn}", upn);
                throw;
            }
        }

        public async Task<FeedbackEntry?> UpdateInAppFeedbackAsync(string upn, Func<FeedbackEntry?, FeedbackEntry?> decide)
        {
            var rowKey = upn.ToLowerInvariant();
            for (var attempt = 1; ; attempt++)
            {
                var stored = await TryGetRowAsync(FeedbackEntryType.InApp, rowKey);

                var next = decide(stored == null ? null : MapInApp(stored));
                if (next == null)
                    return null;

                next.Type = FeedbackEntryType.InApp;
                next.Upn = rowKey;
                next.FeedbackId = stored?.GetString("FeedbackId") ?? NewFeedbackId();
                var row = StoreInApp(next);
                CarryTriage(stored, row);
                try
                {
                    // Conditional on what was read: two tabs answering at once must not let a dismissal
                    // replace a rating — the loser decides again on the winner's row.
                    if (stored == null)
                        await _tableClient.AddEntityAsync(row);
                    else
                        await _tableClient.UpdateEntityAsync(row, stored.ETag, TableUpdateMode.Replace);
                    return MapInApp(row);
                }
                catch (RequestFailedException ex) when ((ex.Status == 409 || ex.Status == 412) && attempt < 3)
                {
                    _logger.LogInformation("In-app feedback for {Upn} changed concurrently; deciding again", rowKey);
                }
            }
        }

        // ── Offboarding ────────────────────────────────────────────────────────

        public async Task<FeedbackEntry?> GetOffboardingFeedbackAsync(string historyRowKey)
        {
            if (string.IsNullOrEmpty(historyRowKey))
                throw new ArgumentException("historyRowKey required", nameof(historyRowKey));

            try
            {
                var entity = await _tableClient.GetEntityAsync<TableEntity>(
                    FeedbackEntryType.Offboarding, historyRowKey);
                return MapOffboarding(entity.Value);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading offboarding feedback for {HistoryRowKey}", historyRowKey);
                throw;
            }
        }

        public async Task SaveOffboardingFeedbackAsync(FeedbackEntry entry)
        {
            entry.Type = FeedbackEntryType.Offboarding;
            if (string.IsNullOrEmpty(entry.HistoryRowKey))
                throw new ArgumentException(
                    "HistoryRowKey required for offboarding feedback", nameof(entry));
            try
            {
                // A second comment in the same offboarding replaces the row and keeps its id. Conditional on
                // what was read, so an operator's triage written in between is carried, never overwritten.
                var written = await TableCasRetry.RunAsync(async () =>
                {
                    var stored = await TryGetRowAsync(FeedbackEntryType.Offboarding, entry.HistoryRowKey);
                    entry.FeedbackId = stored?.GetString("FeedbackId") ?? NewFeedbackId();
                    var row = StoreOffboarding(entry);
                    CarryTriage(stored, row);
                    if (stored == null)
                        await _tableClient.AddEntityAsync(row);
                    else
                        await _tableClient.UpdateEntityAsync(row, stored.ETag, TableUpdateMode.Replace);
                    return true;
                }, "SaveOffboardingFeedback", Constants.TableNames.Feedback,
                    $"{FeedbackEntryType.Offboarding}/{entry.HistoryRowKey}", metrics: null, _logger);
                if (!written)
                    throw new InvalidOperationException(
                        $"Offboarding feedback {entry.HistoryRowKey} kept changing concurrently; nothing was saved.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error saving offboarding feedback for {HistoryRowKey}", entry.HistoryRowKey);
                throw;
            }
        }

        // ── General ────────────────────────────────────────────────────────────

        public async Task SaveGeneralFeedbackAsync(FeedbackEntry entry)
        {
            entry.Type = FeedbackEntryType.General;
            entry.InteractedAt ??= DateTime.UtcNow;
            entry.Upn = entry.Upn.ToLowerInvariant();
            entry.FeedbackId = NewFeedbackId();
            try
            {
                // Insert, never upsert: every submission is its own row.
                await _tableClient.AddEntityAsync(StoreGeneral(entry));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving general feedback for {Upn}", entry.Upn);
                throw;
            }
        }

        public async Task<int> CountGeneralFeedbackSinceAsync(string upn, DateTime sinceUtc)
        {
            var normalizedUpn = upn.ToLowerInvariant();
            // Newest-first RowKeys: a row at or after sinceUtc has an inverted-tick prefix <= that of
            // sinceUtc, so everything below the prefix of the tick before sinceUtc is in the window.
            var bound = RowKeyCodec.InvertedTicks(sinceUtc.AddTicks(-1));
            var filter = $"PartitionKey eq '{FeedbackEntryType.General}' and RowKey lt '{bound}' " +
                         $"and Upn eq '{normalizedUpn.Replace("'", "''")}'";
            var count = 0;
            await foreach (var entity in _tableClient.QueryAsync<TableEntity>(
                filter, select: new[] { "PartitionKey", "Upn", "InteractedAt" }))
            {
                // The service filter is the efficient bound; the same conditions are re-checked here.
                if (entity.PartitionKey == FeedbackEntryType.General
                    && string.Equals(entity.GetString("Upn"), normalizedUpn, StringComparison.Ordinal)
                    && entity.GetDateTime("InteractedAt") is DateTime at && at >= sinceUtc)
                {
                    count++;
                }
            }
            return count;
        }

        // ── Reports ────────────────────────────────────────────────────────────

        public async Task<List<FeedbackEntry>> GetAllAsync()
        {
            var entries = new List<FeedbackEntry>();
            try
            {
                await foreach (var entity in _tableClient.QueryAsync<TableEntity>())
                    entries.Add(Map(entity));
                return entries;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading all feedback entries");
                throw;
            }
        }

        // ── Operator triage ────────────────────────────────────────────────────

        public async Task<FeedbackEntry?> UpdateTriageAsync(string feedbackId, Func<FeedbackEntry, FeedbackTriage?> decide)
        {
            // The id is a column of every kind, so one filtered read finds the row in whichever partition it lives;
            // the match is checked again here, the filter is only the efficient bound. A projection returns only the
            // columns it names, the keys included.
            TableEntity? located = null;
            var filter = $"FeedbackId eq '{feedbackId.Replace("'", "''")}'";
            await foreach (var entity in _tableClient.QueryAsync<TableEntity>(
                filter, select: new[] { "PartitionKey", "RowKey", "FeedbackId" }))
            {
                if (string.Equals(entity.GetString("FeedbackId"), feedbackId, StringComparison.Ordinal))
                {
                    located = entity;
                    break;
                }
            }
            if (located == null)
                return null;

            var (partitionKey, rowKey) = (located.PartitionKey, located.RowKey);
            FeedbackEntry? result = null;
            var settled = false;
            var written = await TableCasRetry.RunAsync(async () =>
            {
                var stored = await TryGetRowAsync(partitionKey, rowKey);
                result = stored == null ? null : Map(stored);
                var triage = result == null ? null : decide(result);
                if (triage == null)
                {
                    // Gone since the lookup, or nothing to change: settled without a write.
                    settled = true;
                    return false;
                }

                // Replace (never Merge, which cannot remove a column), conditional on what was read; the row's
                // other columns are written back as read.
                WriteTriage(stored!, triage);
                await _tableClient.UpdateEntityAsync(stored!, stored!.ETag, TableUpdateMode.Replace);
                result = Map(stored!);
                return true;
            }, "UpdateFeedbackTriage", Constants.TableNames.Feedback, $"{partitionKey}/{rowKey}", metrics: null, _logger);

            if (!written && !settled)
                throw new InvalidOperationException($"Feedback {feedbackId} kept changing concurrently; nothing was saved.");
            return result;
        }

        // ── Store / Map (memory: feedback_table_storage_serialization) ─────────

        private async Task<TableEntity?> TryGetRowAsync(string partitionKey, string rowKey)
        {
            try
            {
                return (await _tableClient.GetEntityAsync<TableEntity>(partitionKey, rowKey)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        private static FeedbackEntry Map(TableEntity e) => e.PartitionKey switch
        {
            FeedbackEntryType.InApp => MapInApp(e),
            FeedbackEntryType.Offboarding => MapOffboarding(e),
            FeedbackEntryType.General => MapGeneral(e),
            _ => MapUnknown(e),
        };

        private static TableEntity StoreInApp(FeedbackEntry e) =>
            new(FeedbackEntryType.InApp, e.Upn.ToLowerInvariant())
            {
                ["TenantId"] = e.TenantId,
                ["DisplayName"] = e.DisplayName,
                ["Rating"] = e.Rating,
                ["Comment"] = e.Comment,
                ["Dismissed"] = e.Dismissed,
                ["Submitted"] = e.Submitted,
                ["DismissCount"] = e.DismissCount,
                ["InteractedAt"] = e.InteractedAt,
                ["FeedbackId"] = e.FeedbackId,
            };

        private static FeedbackEntry MapInApp(TableEntity e)
        {
            var dismissed = e.GetBoolean("Dismissed") ?? false;
            var submitted = e.GetBoolean("Submitted") ?? false;
            return ReadTriage(e, new FeedbackEntry
            {
                Type = FeedbackEntryType.InApp,
                Upn = e.RowKey,
                TenantId = e.GetString("TenantId") ?? string.Empty,
                DisplayName = e.GetString("DisplayName") ?? string.Empty,
                Rating = e.GetInt32("Rating"),
                Comment = e.GetString("Comment"),
                Dismissed = dismissed,
                Submitted = submitted,
                // Rows from before the count existed: one recorded dismissal at most.
                DismissCount = e.GetInt32("DismissCount") ?? (dismissed && !submitted ? 1 : 0),
                InteractedAt = e.GetDateTime("InteractedAt"),
                FeedbackId = e.GetString("FeedbackId"),
            });
        }

        private static TableEntity StoreOffboarding(FeedbackEntry e) =>
            new(FeedbackEntryType.Offboarding, e.HistoryRowKey!)
            {
                ["TenantId"] = e.TenantId,
                ["Upn"] = e.Upn,
                ["DisplayName"] = e.DisplayName,
                ["DomainName"] = e.DomainName,
                ["Comment"] = e.Comment,
                ["InteractedAt"] = e.InteractedAt,
                ["FeedbackId"] = e.FeedbackId,
            };

        private static FeedbackEntry MapOffboarding(TableEntity e) => ReadTriage(e, new()
        {
            Type = FeedbackEntryType.Offboarding,
            HistoryRowKey = e.RowKey,
            TenantId = e.GetString("TenantId") ?? string.Empty,
            Upn = e.GetString("Upn") ?? string.Empty,
            DisplayName = e.GetString("DisplayName") ?? string.Empty,
            DomainName = e.GetString("DomainName"),
            Comment = e.GetString("Comment"),
            InteractedAt = e.GetDateTime("InteractedAt"),
            FeedbackId = e.GetString("FeedbackId"),
        });

        private static TableEntity StoreGeneral(FeedbackEntry e) =>
            new(FeedbackEntryType.General, $"{RowKeyCodec.InvertedTicks(e.InteractedAt!.Value)}_{e.FeedbackId}")
            {
                ["TenantId"] = e.TenantId,
                ["Upn"] = e.Upn,
                ["DisplayName"] = e.DisplayName,
                ["DomainName"] = e.DomainName,
                ["Comment"] = e.Comment,
                ["ContactEmail"] = e.ContactEmail,
                ["InteractedAt"] = e.InteractedAt,
                ["FeedbackId"] = e.FeedbackId,
            };

        private static FeedbackEntry MapGeneral(TableEntity e) => ReadTriage(e, new()
        {
            Type = FeedbackEntryType.General,
            FeedbackId = e.GetString("FeedbackId"),
            TenantId = e.GetString("TenantId") ?? string.Empty,
            Upn = e.GetString("Upn") ?? string.Empty,
            DisplayName = e.GetString("DisplayName") ?? string.Empty,
            DomainName = e.GetString("DomainName"),
            Comment = e.GetString("Comment"),
            ContactEmail = e.GetString("ContactEmail"),
            InteractedAt = e.GetDateTime("InteractedAt"),
        });

        // Defensive fall-through. The Feedback table is owned by this repository so any
        // unknown PartitionKey indicates a data-quality issue; we still want to return the
        // row in /feedback/all so it surfaces on the Reports page rather than vanish.
        private static FeedbackEntry MapUnknown(TableEntity e) => ReadTriage(e, new()
        {
            Type = e.PartitionKey,
            Upn = e.RowKey,
            TenantId = e.GetString("TenantId") ?? string.Empty,
            Comment = e.GetString("Comment"),
            InteractedAt = e.GetDateTime("InteractedAt"),
            FeedbackId = e.GetString("FeedbackId"),
        });

        // ── Triage columns: written only by UpdateTriageAsync, carried by the sender's writes ──

        private const string HandledAtColumn = "HandledAt";
        private const string HandledByColumn = "HandledBy";
        private const string AdminNoteColumn = "AdminNote";

        private static FeedbackEntry ReadTriage(TableEntity e, FeedbackEntry entry)
        {
            entry.HandledAt = e.GetDateTime(HandledAtColumn);
            entry.HandledBy = e.GetString(HandledByColumn);
            entry.AdminNote = e.GetString(AdminNoteColumn);
            return entry;
        }

        private static void WriteTriage(TableEntity e, FeedbackTriage triage)
        {
            SetOrRemove(e, HandledAtColumn, triage.HandledAt);
            SetOrRemove(e, HandledByColumn, triage.HandledBy);
            SetOrRemove(e, AdminNoteColumn, triage.AdminNote);
        }

        /// <summary>
        /// A sender's rewrite of the row keeps the operator's note, and the Done stamp only while the comment it was
        /// given for is unchanged: new text reopens the entry.
        /// </summary>
        private static void CarryTriage(TableEntity? stored, TableEntity next)
        {
            if (stored == null)
                return;
            var sameText = string.Equals(stored.GetString("Comment"), next.GetString("Comment"), StringComparison.Ordinal);
            WriteTriage(next, new FeedbackTriage
            {
                HandledAt = sameText ? stored.GetDateTime(HandledAtColumn) : null,
                HandledBy = sameText ? stored.GetString(HandledByColumn) : null,
                AdminNote = stored.GetString(AdminNoteColumn),
            });
        }

        private static void SetOrRemove(TableEntity e, string column, object? value)
        {
            if (value == null)
                e.Remove(column);
            else
                e[column] = value;
        }

        // Same shape as a session report id. Minted once per row; every later write of the row keeps it.
        private static string NewFeedbackId() => Guid.NewGuid().ToString("N")[..12];
    }
}
