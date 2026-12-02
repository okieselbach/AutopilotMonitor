using System.Collections.Generic;
using System.Threading.Tasks;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Services.PrincipalRename;

/// <summary>The tables a UPN change moves rows in (D-456).</summary>
public enum RenameTable
{
    IdentityBindings,
    GlobalAdmins,
    McpUsers,
    TenantAdmins,
    DelegatedAdmins,
    TenantGroupAssignments,
}

/// <summary>How a conditional write ended. Any other failure (throttling, outage) throws.</summary>
public enum RowWriteResult
{
    /// <summary>Written.</summary>
    Done,

    /// <summary>404: the row to delete, update or move is gone (revoked, or moved by a concurrent run).</summary>
    Gone,

    /// <summary>412: the row changed after it was read.</summary>
    Changed,

    /// <summary>409: the row to insert already exists.</summary>
    Exists,
}

/// <summary>
/// Raw row access for <see cref="PrincipalRenameService"/>. Rows travel as whole <see cref="TableEntity"/> values, so a
/// copy keeps every column, including ones no typed entity declares. Deletes, merges and moves are conditional on the
/// ETag the row was read with, and their outcome is what the move protocol decides on: a revoke between read and
/// write surfaces as <see cref="RowWriteResult.Gone"/> or <see cref="RowWriteResult.Changed"/>, never as a lost update.
/// An insert, merge or move that answers <see cref="RowWriteResult.Done"/> sets the ETag of the row it wrote (the
/// target of a move) to the stored version, so evidence can name exactly that version (D-458); it clears it when the
/// service reports none.
/// </summary>
public interface IPrincipalRenameStore
{
    /// <summary>Identity bindings homed in <paramref name="tenantId"/> and pinned to <paramref name="objectId"/>.</summary>
    Task<IReadOnlyList<TableEntity>> FindBindingAnchorsAsync(string tenantId, string objectId);

    /// <summary>Member rows in the tenant's own partition pinned to <paramref name="objectId"/>.</summary>
    Task<IReadOnlyList<TableEntity>> FindMemberAnchorsAsync(string tenantId, string objectId);

    /// <summary>The evidence rows of the account (<see cref="RenameEvidence"/>).</summary>
    Task<IReadOnlyList<TableEntity>> FindEvidenceAsync(string tenantId, string objectId);

    /// <summary>Writes an evidence row, replacing the one under the same key: the newest evidence for a role row counts.</summary>
    Task RecordEvidenceAsync(TableEntity evidence);

    /// <summary>One row, or null when it does not exist.</summary>
    Task<TableEntity?> GetAsync(RenameTable table, string partitionKey, string rowKey);

    /// <summary>Every row of one partition.</summary>
    Task<IReadOnlyList<TableEntity>> GetPartitionAsync(RenameTable table, string partitionKey);

    /// <summary>Insert; <see cref="RowWriteResult.Exists"/> when the key is taken.</summary>
    Task<RowWriteResult> InsertAsync(RenameTable table, TableEntity row);

    /// <summary>Delete, conditional on the row's ETag.</summary>
    Task<RowWriteResult> DeleteAsync(RenameTable table, TableEntity row);

    /// <summary>Merge the row's columns into the stored row, conditional on the row's ETag.</summary>
    Task<RowWriteResult> MergeAsync(RenameTable table, TableEntity row);

    /// <summary>
    /// One entity-group transaction in a single partition: delete <paramref name="source"/> (conditional on its ETag)
    /// and insert <paramref name="target"/>. Both happen or neither does.
    /// </summary>
    Task<RowWriteResult> MoveWithinPartitionAsync(RenameTable table, TableEntity source, TableEntity target);
}
