using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>
    /// One table row of a session copy with its logical values: a column the store keeps in chunks
    /// (<c>Name_0..Name_n</c> plus <c>Name_ChunkCount</c>) is one value here, so a replacement or a leak can never
    /// straddle a chunk boundary, and it is chunked again when the row is written.
    /// </summary>
    internal sealed class SessionCopyRow
    {
        private const string ChunkCountSuffix = "_ChunkCount";

        public SessionCopyRow(string table, string partitionKey, string rowKey)
        {
            Table = table;
            PartitionKey = partitionKey;
            RowKey = rowKey;
        }

        public string Table { get; }
        public string PartitionKey { get; set; }
        public string RowKey { get; set; }

        /// <summary>Typed column values: string, bool, int, long, double, DateTime (UTC), Guid or byte[].</summary>
        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);

        /// <summary>Columns the source stored in chunks; they are written chunked again.</summary>
        public HashSet<string> ChunkedColumns { get; } = new(StringComparer.Ordinal);

        /// <summary>The row from a deletion manifest dump, with every chunked column joined.</summary>
        public static SessionCopyRow FromDump(string table, DeletionRowDump dump)
        {
            var row = new SessionCopyRow(table, dump.Pk, dump.Rk);
            foreach (var (column, value) in dump.Props)
                row.Values[column] = TableStorageService.ConvertFromPropValue(value);
            row.JoinChunks();
            return row;
        }

        public string? GetString(string column)
            => Values.TryGetValue(column, out var value) ? value as string : null;

        /// <summary>The entity to insert, with chunked columns split again.</summary>
        public TableEntity ToEntity()
        {
            var entity = new TableEntity(PartitionKey, RowKey);
            foreach (var (column, value) in Values.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                if (value is string text && IsChunked(column))
                {
                    foreach (var (part, chunk) in TableStorageChunking.ChunkProperty(column, text))
                        entity[part] = chunk;
                }
                else
                {
                    entity[column] = value;
                }
            }
            return entity;
        }

        /// <summary>A column the writer of the table chunks, or one the source row had in chunks.</summary>
        public bool IsChunked(string column)
            => ChunkedColumns.Contains(column) || SessionCopyTables.IsChunkedColumn(Table, column);

        private void JoinChunks()
        {
            foreach (var countColumn in Values.Keys.Where(k => k.EndsWith(ChunkCountSuffix, StringComparison.Ordinal)).ToList())
            {
                var name = countColumn.Substring(0, countColumn.Length - ChunkCountSuffix.Length);
                if (!int.TryParse(Convert.ToString(Values[countColumn], CultureInfo.InvariantCulture), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var count) || count <= 0)
                    continue;

                var joined = new StringBuilder();
                for (var i = 0; i < count; i++)
                {
                    var part = name + "_" + i.ToString(CultureInfo.InvariantCulture);
                    if (Values.TryGetValue(part, out var chunk) && chunk is string text)
                        joined.Append(text);
                    Values.Remove(part);
                }
                Values.Remove(countColumn);

                // A non-empty single column wins over chunks, as the readers' reassembly does.
                if (!(Values.TryGetValue(name, out var single) && single is string s && s.Length > 0))
                    Values[name] = joined.ToString();
                ChunkedColumns.Add(name);
            }
        }
    }

    /// <summary>The tables a session copy writes and how it treats each of them.</summary>
    internal static class SessionCopyTables
    {
        /// <summary>
        /// Every table of the deletion manifest the copy knows. A manifest table missing here blocks the copy until
        /// someone decides how it is copied; it is never copied by guess.
        /// </summary>
        public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
        {
            Constants.TableNames.Events,
            Constants.TableNames.RuleResults,
            Constants.TableNames.AppInstallSummaries,
            Constants.TableNames.VulnerabilityReports,
            Constants.TableNames.DeviceSnapshot,
            Constants.TableNames.EventSessionIndex,
            Constants.TableNames.Signals,
            Constants.TableNames.DecisionTransitions,
            Constants.TableNames.EventTypeIndex,
            Constants.TableNames.CveIndex,
            Constants.TableNames.SessionTimeBreakdowns,
            Constants.TableNames.SessionAnnotations,
            Constants.TableNames.SessionInventoryContributions,
            Constants.TableNames.SessionTenantLookup,
            Constants.TableNames.SessionsIndex,
            Constants.TableNames.Sessions,
        };

        /// <summary>Read for the report only: the copy gets notes of its own.</summary>
        public static bool IsReportOnly(string table) => table == Constants.TableNames.SessionAnnotations;

        /// <summary>Written fresh for the copy instead of being copied.</summary>
        public static bool IsGenerated(string table) => table == Constants.TableNames.SessionTenantLookup;

        /// <summary>The contributions row's software keys (JSON, or compressed JSON in base64).</summary>
        public const string ContributionKeysColumn = "SoftwareKeysJson";

        /// <summary>
        /// Encoded data the leak scan and the fingerprint skip: the contributions row's keys are written from the
        /// counters, which are scanned and fingerprinted themselves, and a short source value can turn up in base64 by
        /// chance.
        /// </summary>
        public static bool IsEncodedColumn(string table, string column)
            => table == Constants.TableNames.SessionInventoryContributions && column == ContributionKeysColumn;

        public static bool IsChunkedColumn(string table, string column)
            => (column == "PayloadJson" && (table == Constants.TableNames.Signals || table == Constants.TableNames.DecisionTransitions))
               || (column == "ReportJson" && table == Constants.TableNames.VulnerabilityReports);
    }

    /// <summary>SHA-256 over a canonical text of everything a copy writes.</summary>
    internal sealed class SessionCopyFingerprint : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Add(string label, string? value)
        {
            Append(label);
            Append("\u001f");
            Append(value ?? "\u0000");
            Append("\u001e");
        }

        public void AddRow(SessionCopyRow row)
        {
            Add("row", row.Table + "\u001f" + row.PartitionKey + "\u001f" + row.RowKey);
            foreach (var (column, value) in row.Values.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                if (!SessionCopyTables.IsEncodedColumn(row.Table, column))
                    Add(column, Canonical(value));
            }
        }

        public string Finish() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

        public void Dispose() => _hash.Dispose();

        /// <summary>Type-tagged invariant text of a column value.</summary>
        internal static string Canonical(object? value) => value switch
        {
            null => "null:",
            string s => "s:" + s,
            bool b => "b:" + (b ? "true" : "false"),
            int i => "i:" + i.ToString(CultureInfo.InvariantCulture),
            long l => "l:" + l.ToString(CultureInfo.InvariantCulture),
            double d => "d:" + d.ToString("R", CultureInfo.InvariantCulture),
            DateTime dt => "t:" + dt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
            DateTimeOffset dto => "t:" + dto.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
            Guid g => "g:" + g.ToString("D"),
            byte[] bytes => "x:" + Convert.ToBase64String(bytes),
            _ => "?:" + Convert.ToString(value, CultureInfo.InvariantCulture),
        };

        private void Append(string text) => _hash.AppendData(Encoding.UTF8.GetBytes(text));
    }
}
