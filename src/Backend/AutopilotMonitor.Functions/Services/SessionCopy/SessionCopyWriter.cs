using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>A copy whose handle exists already: another copy with the same plan runs or was interrupted.</summary>
    internal sealed class SessionCopyConflictException : Exception
    {
        public SessionCopyConflictException(string message) : base(message)
        {
        }
    }

    /// <summary>A write failed; the rows written before it were removed again unless <see cref="RolledBack"/> is false.</summary>
    internal sealed class SessionCopyWriteException : Exception
    {
        public SessionCopyWriteException(string message, bool rolledBack, IReadOnlyList<string> rollbackProblems, Exception inner)
            : base(message, inner)
        {
            RolledBack = rolledBack;
            RollbackProblems = rollbackProblems;
        }

        public bool RolledBack { get; }
        public IReadOnlyList<string> RollbackProblems { get; }
    }

    /// <summary>
    /// Writes a clean plan, insert only, in an order that keeps every crash recoverable:
    /// <list type="number">
    ///   <item>the EventSessionIndex handle, first and as the lock: a second copy with the same plan fails on it, and
    ///   the orphan sweep finds everything written after it through it (a fresh handle is safe from the sweep for
    ///   two hours);</item>
    ///   <item>the session tables, in entity-group transactions;</item>
    ///   <item>the target's software inventory counters, before the contributions row, so a crash in between leaves
    ///   a counter one too high, never one too low;</item>
    ///   <item>the contributions row, through which deletion and the sweep lower the counters again;</item>
    ///   <item>the tenant lookup row and the annotations;</item>
    ///   <item>the SessionsIndex row, then the Sessions row: from here the session is in the portal.</item>
    /// </list>
    /// A failure removes what was written in reverse order. The contributions row goes before the counters: if it
    /// cannot be removed, the counters stay for the sweep, which lowers them through that row (never twice). The
    /// handle goes last, and only when everything else is gone.
    /// </summary>
    internal sealed class SessionCopyWriter
    {
        private const int CounterParallelism = 8;

        private readonly ISessionCopyStore _store;
        private readonly ILogger _logger;

        public SessionCopyWriter(ISessionCopyStore store, ILogger logger)
        {
            _store = store;
            _logger = logger;
        }

        /// <summary>
        /// Writes <paramref name="plan"/> plus <paramref name="annotations"/>. Caller cancellation counts only until
        /// the handle is written; after that the copy runs to its end or is rolled back.
        /// </summary>
        public async Task WriteAsync(
            SessionCopyPlan plan, string targetTenantId, IReadOnlyList<TableEntity> annotations, CancellationToken ct)
        {
            var handle = plan.Rows.Single(r => r.Table == Constants.TableNames.EventSessionIndex);
            ct.ThrowIfCancellationRequested();
            try
            {
                await _store.InsertEntityAsync(handle.Table, handle.ToEntity(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (RequestFailedException ex) when (StorageErrors.IsAlreadyExists(ex))
            {
                throw new SessionCopyConflictException(
                    $"A copy with this plan token is running or was interrupted (handle {targetTenantId}/{plan.NewSessionId} exists).");
            }

            var written = new Written(handle);
            try
            {
                await WriteRestAsync(plan, targetTenantId, annotations, written).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var problems = await RollbackAsync(targetTenantId, written).ConfigureAwait(false);
                foreach (var problem in problems)
                    _logger.LogWarning("SessionCopy rollback of {TargetTenantId}/{NewSessionId}: {Problem}", targetTenantId, plan.NewSessionId, problem);
                throw new SessionCopyWriteException(
                    problems.Count == 0
                        ? $"The copy failed and was removed again: {ex.Message}"
                        : $"The copy failed and could not be removed completely ({string.Join("; ", problems)}); the orphan sweep removes the rest within a day.",
                    problems.Count == 0, problems, ex);
            }
        }

        private async Task WriteRestAsync(SessionCopyPlan plan, string targetTenantId, IReadOnlyList<TableEntity> annotations, Written written)
        {
            var none = CancellationToken.None;

            foreach (var group in plan.Rows
                         .Where(r => SessionCopyWriteOrder.IsBulk(r.Table))
                         .GroupBy(r => r.Table, StringComparer.Ordinal)
                         .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var table = group.Key;
                await _store.InsertEntitiesAsync(table, group.Select(r => r.ToEntity()).ToList(),
                    batch => written.Attempted(table, batch), none).ConfigureAwait(false);
            }

            using (var slots = new SemaphoreSlim(CounterParallelism))
            {
                await Task.WhenAll(plan.Counters.Select(async counter =>
                {
                    await slots.WaitAsync(none).ConfigureAwait(false);
                    try
                    {
                        await _store.IncrementSoftwareInventoryEntryAsync(targetTenantId, counter, plan.NewSessionId, none).ConfigureAwait(false);
                        written.Counted(counter);
                    }
                    finally
                    {
                        slots.Release();
                    }
                })).ConfigureAwait(false);
            }

            foreach (var table in SessionCopyWriteOrder.Singles)
            {
                foreach (var row in plan.Rows.Where(r => r.Table == table))
                    await InsertAsync(row.ToEntity(), table, written).ConfigureAwait(false);

                // The annotations go in just before the session rows: a session never shows without its notes.
                if (table == Constants.TableNames.SessionTenantLookup)
                {
                    foreach (var annotation in annotations)
                        await InsertAsync(annotation, Constants.TableNames.SessionAnnotations, written).ConfigureAwait(false);
                }
            }
        }

        private async Task InsertAsync(TableEntity entity, string table, Written written)
        {
            written.Attempted(table, new[] { entity });
            await _store.InsertEntityAsync(table, entity, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>Removes what <paramref name="written"/> recorded; never throws, returns what it could not remove.</summary>
        private async Task<List<string>> RollbackAsync(string targetTenantId, Written written)
        {
            var problems = new List<string>();
            var none = CancellationToken.None;

            async Task<bool> DeleteAsync(string table)
            {
                var keys = written.KeysOf(table);
                if (keys.Count == 0)
                    return true;
                try
                {
                    await _store.DeleteByExactKeysInBatchesAsync(table, keys, none).ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex)
                {
                    problems.Add($"{table}: {keys.Count} row(s) not removed ({ex.Message})");
                    return false;
                }
            }

            var contributionsGone = true;
            foreach (var table in SessionCopyWriteOrder.Singles.Reverse())
            {
                if (table == Constants.TableNames.SessionTenantLookup)
                    await DeleteAsync(Constants.TableNames.SessionAnnotations).ConfigureAwait(false);
                var gone = await DeleteAsync(table).ConfigureAwait(false);
                if (table == Constants.TableNames.SessionInventoryContributions)
                    contributionsGone = gone;
            }

            // The contributions row came after every counter. Gone (or never written): lower the counters here.
            // Still there: leave them to the sweep, which lowers them through that row.
            if (contributionsGone)
            {
                foreach (var counter in written.Counters)
                {
                    try
                    {
                        await _store.DecrementSoftwareInventoryEntryAsync(targetTenantId, counter.NormalizedVendor, counter.NormalizedName, counter.NormalizedVersion, none).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        problems.Add($"SoftwareInventory: counter {counter.NormalizedVendor}/{counter.NormalizedName}/{counter.NormalizedVersion} not lowered ({ex.Message})");
                    }
                }
            }

            foreach (var table in written.Tables.Where(SessionCopyWriteOrder.IsBulk).OrderByDescending(t => t, StringComparer.Ordinal))
                await DeleteAsync(table).ConfigureAwait(false);

            if (problems.Count == 0)
                await DeleteAsync(Constants.TableNames.EventSessionIndex).ConfigureAwait(false);
            else
                problems.Add($"{Constants.TableNames.EventSessionIndex}: handle kept so the orphan sweep finds the rest");
            return problems;
        }

        /// <summary>What a copy may have written so far: every row whose write was started, every counter raised.</summary>
        private sealed class Written
        {
            private readonly object _gate = new();
            private readonly Dictionary<string, List<(string Pk, string Rk)>> _keys = new(StringComparer.Ordinal);
            private readonly List<SoftwareInventoryItem> _counters = new();

            public Written(SessionCopyRow handle)
            {
                Attempted(handle.Table, new[] { handle.ToEntity() });
            }

            public IEnumerable<string> Tables
            {
                get
                {
                    lock (_gate)
                        return _keys.Keys.ToList();
                }
            }

            public IReadOnlyList<SoftwareInventoryItem> Counters
            {
                get
                {
                    lock (_gate)
                        return _counters.ToList();
                }
            }

            public void Attempted(string table, IEnumerable<TableEntity> entities)
            {
                lock (_gate)
                {
                    if (!_keys.TryGetValue(table, out var keys))
                        _keys[table] = keys = new List<(string Pk, string Rk)>();
                    keys.AddRange(entities.Select(e => (e.PartitionKey, e.RowKey)));
                }
            }

            public void Counted(SoftwareInventoryItem counter)
            {
                lock (_gate)
                    _counters.Add(counter);
            }

            public IReadOnlyList<(string Pk, string Rk)> KeysOf(string table)
            {
                lock (_gate)
                    return _keys.TryGetValue(table, out var keys) ? keys.ToList() : new List<(string Pk, string Rk)>();
            }
        }
    }

    /// <summary>Which rows the writer inserts one by one at the end, and in which order.</summary>
    internal static class SessionCopyWriteOrder
    {
        /// <summary>Inserted one by one after the counters, in this order; the annotations go in after the lookup row.</summary>
        public static readonly IReadOnlyList<string> Singles = new[]
        {
            Constants.TableNames.SessionInventoryContributions,
            Constants.TableNames.SessionTenantLookup,
            Constants.TableNames.SessionsIndex,
            Constants.TableNames.Sessions,
        };

        /// <summary>Written in batches after the handle and before the counters.</summary>
        public static bool IsBulk(string table)
            => table != Constants.TableNames.EventSessionIndex
               && table != Constants.TableNames.SessionAnnotations
               && !Singles.Contains(table);
    }
}
