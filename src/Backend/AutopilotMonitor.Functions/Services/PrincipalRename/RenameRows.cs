using System;
using System.Collections.Generic;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.PrincipalRename;

/// <summary>Column names and raw-row helpers of the move protocol (D-456).</summary>
internal static class RenameRows
{
    public const string Upn = "Upn";
    public const string TenantId = "TenantId";
    public const string ObjectId = "ObjectId";
    public const string ObjectIdPinnedDate = "ObjectIdPinnedDate";
    public const string IsEnabled = "IsEnabled";
    public const string RenamedFrom = "RenamedFrom";
    public const string RenamedAt = "RenamedAt";

    /// <summary>When the binding was created or last rebound; a pin and a move keep it (D-462).</summary>
    public const string BoundDate = "BoundDate";

    // Where a TableEntity keeps its ETag, next to the columns.
    private const string ETagKey = "odata.etag";

    // Keys the SDK keeps in a TableEntity next to the columns; a copy under new keys never carries them.
    private static readonly HashSet<string> SystemKeys = new(StringComparer.Ordinal)
    {
        "PartitionKey", "RowKey", "Timestamp", ETagKey,
    };

    /// <summary>
    /// The row under new keys with every column it has, including ones no typed entity declares, so a move never
    /// resets a flag, a role or a plan the way the Add/Upsert writers would. The UPN column names the new UPN and
    /// <see cref="RenamedFrom"/> the old one; <paramref name="renamedAt"/> stamps an anchor for the rename brake.
    /// </summary>
    public static TableEntity Copy(TableEntity source, string partitionKey, string rowKey, string upn, string renamedFrom, DateTimeOffset? renamedAt)
    {
        var copy = new TableEntity(partitionKey, rowKey);
        foreach (var column in source)
        {
            if (!SystemKeys.Contains(column.Key) && column.Value != null)
                copy[column.Key] = column.Value;
        }
        copy[Upn] = upn;
        copy[RenamedFrom] = renamedFrom;
        if (renamedAt.HasValue)
            copy[RenamedAt] = renamedAt.Value;
        return copy;
    }

    /// <summary>The row's keys and every column, for an ops event a manual restore can be made from.</summary>
    public static Dictionary<string, object> Snapshot(TableEntity row)
    {
        var snapshot = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["PartitionKey"] = row.PartitionKey,
            ["RowKey"] = row.RowKey,
        };
        foreach (var column in row)
        {
            if (!SystemKeys.Contains(column.Key) && column.Value != null)
                snapshot[column.Key] = column.Value;
        }
        return snapshot;
    }

    /// <summary>An empty merge for the row, conditional on the ETag it was read with.</summary>
    public static TableEntity Patch(TableEntity row) => new(row.PartitionKey, row.RowKey) { ETag = row.ETag };

    /// <summary>
    /// Leaves the row without an ETag. Assigning <c>default</c> would not: the SDK stores the text of the default ETag,
    /// which reads back as a version.
    /// </summary>
    public static void ForgetVersion(TableEntity row) => row.Remove(ETagKey);

    public static string? Text(TableEntity row, string column) => row.TryGetValue(column, out var value) ? value as string : null;

    /// <summary>A boolean column; a missing one counts as true, like the typed entities' default for IsEnabled.</summary>
    public static bool Flag(TableEntity row, string column) => !row.TryGetValue(column, out var value) || value is not bool flag || flag;

    /// <summary>A timestamp column as UTC, whichever of the two .NET shapes the row carries it in.</summary>
    public static DateTime? Utc(TableEntity row, string column) => row.TryGetValue(column, out var value)
        ? value switch
        {
            DateTimeOffset offset => offset.UtcDateTime,
            DateTime dateTime => dateTime.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc) : dateTime.ToUniversalTime(),
            _ => null,
        }
        : null;

    /// <summary>Two ids (GUID text) are the same account or tenant, whatever their letter case.</summary>
    public static bool SameId(string? left, string? right)
        => !string.IsNullOrEmpty(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The row grants nothing. Moving it can only restrict the account its anchor binds (D-458).</summary>
    public static bool IsDisabled(TableEntity row) => !Flag(row, IsEnabled);
}
