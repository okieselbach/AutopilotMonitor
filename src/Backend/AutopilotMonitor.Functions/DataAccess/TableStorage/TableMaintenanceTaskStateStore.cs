using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Table Storage implementation of <see cref="IMaintenanceTaskStateStore"/> (D-460): table
    /// <c>MaintenanceTaskState</c>, partition <c>task</c> (row key = task name) and partition <c>run</c> (row keys
    /// <c>last</c>, <c>lastSkipped</c>). Single writer: only the run holding the maintenance lease writes, so every write
    /// is a plain replace. An empty table means every task is due once; nothing here is worth a backup.
    /// </summary>
    public sealed class TableMaintenanceTaskStateStore : IMaintenanceTaskStateStore
    {
        internal const string TaskPartition = "task";
        internal const string RunPartition = "run";

        private readonly TableClient _table;

        public TableMaintenanceTaskStateStore(TableStorageService storage)
            : this(storage.GetTableClient(Constants.TableNames.MaintenanceTaskState))
        {
        }

        /// <summary>Test seam: the storage tests point the store at an emulator table of their own.</summary>
        internal TableMaintenanceTaskStateStore(TableClient table)
        {
            _table = table;
        }

        public async Task<IReadOnlyDictionary<string, MaintenanceTaskStateRow>> GetTasksAsync()
        {
            var rows = new Dictionary<string, MaintenanceTaskStateRow>(StringComparer.Ordinal);
            await foreach (var entity in _table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {TaskPartition}")))
                rows[entity.RowKey] = ToTask(entity);
            return rows;
        }

        public Task SaveTaskAsync(MaintenanceTaskStateRow row)
            => _table.UpsertEntityAsync(new TableEntity(TaskPartition, row.Name)
            {
                ["LastRunId"] = row.LastRunId,
                ["LastTriggeredBy"] = row.LastTriggeredBy,
                ["LastStartedAt"] = row.LastStartedAt,
                ["LastDurationMs"] = row.LastDurationMs,
                ["LastOutcome"] = row.LastOutcome,
                ["LastSummary"] = row.LastSummary,
                ["LastError"] = row.LastError,
                ["LastSucceededAt"] = row.LastSucceededAt,
                ["SettledPeriodStart"] = row.SettledPeriodStart,
                ["ConsecutiveFailures"] = row.ConsecutiveFailures,
            }, TableUpdateMode.Replace);

        public async Task DeleteTaskAsync(string name)
        {
            // A missing row answers 404 without throwing.
            await _table.DeleteEntityAsync(TaskPartition, name, ETag.All);
        }

        public async Task<MaintenanceRunStateRow?> GetRunAsync(string key)
        {
            var read = await _table.GetEntityIfExistsAsync<TableEntity>(RunPartition, key);
            return read.HasValue && read.Value != null ? ToRun(read.Value) : null;
        }

        public Task SaveRunAsync(string key, MaintenanceRunStateRow row)
            => _table.UpsertEntityAsync(new TableEntity(RunPartition, key)
            {
                ["RunId"] = row.RunId,
                ["TriggeredBy"] = row.TriggeredBy,
                ["Requested"] = string.Join(",", row.Requested),
                ["StartedAt"] = row.StartedAt,
                ["CurrentTask"] = row.CurrentTask,
                ["FinishedAt"] = row.FinishedAt,
            }, TableUpdateMode.Replace);

        private static MaintenanceTaskStateRow ToTask(TableEntity e) => new MaintenanceTaskStateRow(
            e.RowKey,
            e.GetString("LastRunId") ?? string.Empty,
            e.GetString("LastTriggeredBy") ?? string.Empty,
            e.GetDateTimeOffset("LastStartedAt") ?? DateTimeOffset.MinValue,
            e.GetInt64("LastDurationMs") ?? 0,
            e.GetString("LastOutcome") ?? string.Empty,
            e.GetString("LastSummary"),
            e.GetString("LastError"),
            e.GetDateTimeOffset("LastSucceededAt"),
            e.GetDateTimeOffset("SettledPeriodStart"),
            e.GetInt32("ConsecutiveFailures") ?? 0);

        private static MaintenanceRunStateRow ToRun(TableEntity e) => new MaintenanceRunStateRow(
            e.GetString("RunId") ?? string.Empty,
            e.GetString("TriggeredBy") ?? string.Empty,
            (e.GetString("Requested") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
            e.GetDateTimeOffset("StartedAt") ?? DateTimeOffset.MinValue,
            e.GetString("CurrentTask"),
            e.GetDateTimeOffset("FinishedAt"));
    }
}
