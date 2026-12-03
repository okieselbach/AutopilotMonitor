using System;
using System.Collections.Generic;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.PrincipalRename;

/// <summary>
/// Evidence that an account held a role row (D-458): one row in the identity-binding table, partition
/// <see cref="Partition"/>, per account and role row. It names the version (ETag) of the role row the account held, so
/// any later write to the role row voids it for good, a change undone included: a version never comes back.
/// <para>
/// Row key <c>{tenant id}|{object id}|{table}|{partition key}|{row key}</c>, the two keys escaped, so one prefix query
/// reads all evidence of an account. The <see cref="TenantIdColumn"/> column is the account's home tenant: offboarding
/// that tenant wipes the account's evidence with its bindings.
/// </para>
/// </summary>
internal static class RenameEvidence
{
    /// <summary>The partition of the identity-binding table that holds evidence; the bindings live in <c>Bindings</c>.</summary>
    public const string Partition = "Evidence";

    public const string TenantIdColumn = "TenantId";
    public const string ObjectIdColumn = "ObjectId";
    public const string RoleTableColumn = "RoleTable";
    public const string RolePartitionKeyColumn = "RolePartitionKey";
    public const string RoleRowKeyColumn = "RoleRowKey";

    /// <summary>The ETag of the role row the account held.</summary>
    public const string RoleETagColumn = "RoleETag";

    /// <summary>
    /// When the evidence was recorded, by the clock of the code that wrote it. <see cref="Proves"/> counts evidence for a
    /// cross-tenant row only when it was recorded since the guarding binding's BoundDate (D-462).
    /// </summary>
    public const string RecordedAtColumn = "RecordedAt";

    /// <summary>Every row key of the account's evidence starts with this.</summary>
    public static string Prefix(string tenantId, string objectId) => $"{Id(tenantId)}|{Id(objectId)}|";

    public static string RowKey(string tenantId, string objectId, RenameTable table, string partitionKey, string rowKey)
        => $"{Prefix(tenantId, objectId)}{table}|{Uri.EscapeDataString(partitionKey)}|{Uri.EscapeDataString(rowKey)}";

    /// <summary>The evidence that the account holds <paramref name="row"/> in the version it was read or written with.</summary>
    public static TableEntity For(string tenantId, string objectId, RenameTable table, TableEntity row, DateTimeOffset now)
    {
        if (row.ETag == default)
            throw new ArgumentException("Evidence needs the version of the role row.", nameof(row));
        return new TableEntity(Partition, RowKey(tenantId, objectId, table, row.PartitionKey, row.RowKey))
        {
            [TenantIdColumn] = Id(tenantId),
            [ObjectIdColumn] = Id(objectId),
            [RoleTableColumn] = table.ToString(),
            [RolePartitionKeyColumn] = row.PartitionKey,
            [RoleRowKeyColumn] = row.RowKey,
            [RoleETagColumn] = row.ETag.ToString(),
            [RecordedAtColumn] = now,
        };
    }

    /// <summary>The evidence names exactly this version of the row.</summary>
    public static bool Matches(TableEntity evidence, TableEntity row)
        => row.ETag != default && string.Equals(RenameRows.Text(evidence, RoleETagColumn), row.ETag.ToString(), StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="evidence"/> (the account's evidence by row key) proves that the account holds
    /// <paramref name="row"/> as it is now. With <paramref name="recordedSinceUtc"/> only evidence recorded since then
    /// counts: the binding guarding a cross-tenant row was created or rebound then, and a rebind voids what any account
    /// held before it (D-462). Both times come from the clock of the code that wrote them (the evidence's RecordedAt, the
    /// binding's BoundDate), never from the storage service's.
    /// </summary>
    public static bool Proves(IReadOnlyDictionary<string, TableEntity> evidence, string tenantId, string objectId, RenameTable table,
        TableEntity row, DateTime? recordedSinceUtc)
        => evidence.TryGetValue(RowKey(tenantId, objectId, table, row.PartitionKey, row.RowKey), out var recorded) && Matches(recorded, row)
           && (recordedSinceUtc is not { } since || (RenameRows.Utc(recorded, RecordedAtColumn) is { } at && at >= since));

    /// <summary>The role row an evidence row names; null when it names none this follower knows.</summary>
    public static (RenameTable Table, string PartitionKey, string RowKey)? RoleOf(TableEntity evidence)
    {
        var table = RenameRows.Text(evidence, RoleTableColumn);
        var partitionKey = RenameRows.Text(evidence, RolePartitionKeyColumn);
        var rowKey = RenameRows.Text(evidence, RoleRowKeyColumn);
        // Only the names this code writes: a number or another letter case is a hand edit.
        if (!Enum.TryParse<RenameTable>(table, ignoreCase: false, out var parsed) || parsed.ToString() != table
            || parsed == RenameTable.IdentityBindings || partitionKey == null || rowKey == null)
            return null;
        return (parsed, partitionKey, rowKey);
    }

    private static string Id(string value) => value.Trim().ToLowerInvariant();
}
