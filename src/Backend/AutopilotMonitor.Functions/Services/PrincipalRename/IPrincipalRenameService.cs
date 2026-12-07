using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Security;

namespace AutopilotMonitor.Functions.Services.PrincipalRename;

/// <summary>App setting <c>PrincipalRename__Mode</c> (D-456).</summary>
public enum PrincipalRenameMode
{
    /// <summary>Nothing is detected or moved.</summary>
    Off,

    /// <summary>The move is detected, checked and reported in full, but nothing is written.</summary>
    DryRun,

    /// <summary>The move is carried out.</summary>
    On,
}

/// <summary>What following one previous UPN of the caller did.</summary>
public enum RenameStatus
{
    /// <summary>On the fresh read nothing was anchored there any more, or every row had gone (revoked, or moved by a concurrent run).</summary>
    NothingToMove,

    /// <summary>The token was issued less than the brake window after that UPN's own last move; nothing written.</summary>
    Braked,

    /// <summary>
    /// The new UPN's binding is unpinned and was written after the token was issued (D-462): nothing written, the account's
    /// next token moves it.
    /// </summary>
    AwaitsFreshToken,

    /// <summary>
    /// The new UPN belongs to another identity, Microsoft Entra assigns the previous or the new name to another tenant,
    /// the new UPN's unpinned binding would get its first pin from an account its token does not show to be a member of
    /// the tenant, or a binding changed during the move; a Critical ops event says which.
    /// </summary>
    Refused,

    /// <summary>Dry run: the move was computed and reported, nothing written.</summary>
    DryRun,

    /// <summary>Every row moved or merged into a row the new UPN already had.</summary>
    Moved,

    /// <summary>Rows moved, but some stay under the previous UPN for a later run (a target row bound to another account, or contention).</summary>
    Incomplete,

    /// <summary>
    /// Rows the account never held as they are now (granted, enabled or changed after it last held the previous UPN) stay
    /// there for an operator, and the previous binding with them; whatever the account did hold moved (D-458). The same
    /// for every cross-tenant row when Microsoft Entra knows no tenant for the previous or the new name.
    /// </summary>
    HeldBack,
}

/// <summary>The result for one previous UPN.</summary>
public sealed record AliasOutcome(string PreviousUpn, RenameStatus Status, string? Reason = null);

/// <summary>The result of one <see cref="IPrincipalRenameService.FollowAsync"/> call, one entry per previous UPN found.</summary>
public sealed record RenameOutcome(IReadOnlyList<AliasOutcome> Aliases)
{
    /// <summary>No previous UPN: the caller's anchors all sit under the token's UPN, or the feature is off for the caller.</summary>
    public static RenameOutcome None { get; } = new(Array.Empty<AliasOutcome>());
}

/// <summary>Follows an Entra UPN change of the caller (D-456); see <see cref="PrincipalRenameService"/>.</summary>
public interface IPrincipalRenameService
{
    /// <summary>
    /// Moves every row anchored to the caller's (tid, oid) under another UPN to the caller's UPN. The caller's
    /// <see cref="AdminIdentity.IssuedAtUtc"/> (the token's <c>iat</c>) decides the rename brake and whether the token may
    /// claim an unpinned binding; an identity without one records no evidence and moves nothing past a brake. Throws when
    /// a binding would move and Microsoft Entra gives no answer about the names: nothing was written, a later call asks again.
    /// </summary>
    Task<RenameOutcome> FollowAsync(AdminIdentity caller);

    /// <summary>
    /// The upkeep of the evidence in the maintenance run, every two hours (D-458): deletes every evidence row whose role
    /// row is gone or has been written since, because nothing can make it true again. Writes nothing while the feature is
    /// Off. Returns how many it deleted.
    /// </summary>
    Task<int> RemoveStaleEvidenceAsync();
}
