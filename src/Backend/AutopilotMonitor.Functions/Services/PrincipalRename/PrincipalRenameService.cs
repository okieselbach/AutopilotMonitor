using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure.Data.Tables;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.PrincipalRename;

/// <summary>
/// Follows an Entra UPN change (D-456). Role rows stay keyed on the UPN; the identity anchor is (tid, oid): an identity
/// binding or a TenantAdmins row pinned to that object id. When a validated person token's (tid, oid) is anchored under
/// another UPN, the account's rows move to the token's UPN.
/// <list type="bullet">
/// <item>Only rows that already belong to the account move: the cross-tenant rows (binding, GlobalAdmins, McpUsers,
/// DelegatedAdmins, TenantGroupAssignments) when the previous UPN's binding is anchored, the member row in the token's
/// tenant when it is pinned. Disabled rows move too, so an explicit deny survives.</item>
/// <item>A new UPN that belongs to another identity, or holds cross-tenant rows a new binding would unlock, refuses the
/// move before anything is written (Critical ops event, no hint to the caller).</item>
/// <item>Raw copies keep every column. A row whose previous and new key share a partition moves in one conditional
/// transaction; the others are deleted first (If-Match) and then re-created. A revoke between read and write therefore
/// always wins, and two concurrent runs never both land. The previous binding goes last, so an interrupted move resumes
/// on the next request.</item>
/// <item>A row the new UPN already has wins over the moved one; a member row pinned to another account is never
/// overwritten (the previous row stays, and stays the anchor, until that account has left the name).</item>
/// <item>The brake: a token issued less than an hour after the previous UPN itself received a move never moves it
/// back (old tokens, Entra replication lag, ping-pong).</item>
/// </list>
/// </summary>
public sealed class PrincipalRenameService : IPrincipalRenameService
{
    /// <summary>App setting <c>PrincipalRename__Mode</c>: Off, DryRun or On (default).</summary>
    public const string ModeSetting = "PrincipalRename:Mode";

    /// <summary>App setting <c>PrincipalRename__Tenants</c>: home tenants the mode applies to; empty means all.</summary>
    public const string TenantsSetting = "PrincipalRename:Tenants";

    /// <summary>A token issued less than this after the previous UPN's own move never moves it again.</summary>
    internal static readonly TimeSpan BrakeWindow = TimeSpan.FromHours(1);

    /// <summary>A second move of the same account within this window reports as a Warning.</summary>
    internal static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(24);

    /// <summary>Dry-run reports and refusals: one ops event per account, previous UPN and reason within this window.</summary>
    internal static readonly TimeSpan ReportWindow = TimeSpan.FromHours(1);

    /// <summary>Attempts per row that changes between read and write.</summary>
    internal const int MaxAttempts = 3;

    /// <summary>Audit performer of a move, the same as for the automatic first-admin seat.</summary>
    internal const string AuditPerformer = "system";

    internal const string AuditReason = "UpnChanged";

    private readonly IPrincipalRenameStore _store;
    private readonly IAdminRepository _admins;
    private readonly IPushDeviceRepository _push;
    private readonly IMaintenanceRepository _audit;
    private readonly OpsEventService _ops;
    private readonly LiveStreamRevoker _streams;
    private readonly DelegatedSlotService _slots;
    private readonly MemberObjectIdPin _pin;
    private readonly IMemoryCache _cache;
    private readonly ILogger<PrincipalRenameService> _logger;
    private readonly TimeProvider _time;
    private readonly PrincipalRenameMode _mode;
    private readonly HashSet<string> _tenants;
    private readonly object _reportGate = new();

    public PrincipalRenameService(
        IConfiguration configuration,
        IPrincipalRenameStore store,
        IAdminRepository admins,
        IPushDeviceRepository push,
        IMaintenanceRepository audit,
        OpsEventService ops,
        LiveStreamRevoker streams,
        DelegatedSlotService slots,
        MemberObjectIdPin pin,
        IMemoryCache cache,
        ILogger<PrincipalRenameService> logger)
        : this(configuration, store, admins, push, audit, ops, streams, slots, pin, cache, logger, TimeProvider.System)
    {
    }

    /// <summary>Test seam: a controllable clock.</summary>
    internal PrincipalRenameService(
        IConfiguration configuration,
        IPrincipalRenameStore store,
        IAdminRepository admins,
        IPushDeviceRepository push,
        IMaintenanceRepository audit,
        OpsEventService ops,
        LiveStreamRevoker streams,
        DelegatedSlotService slots,
        MemberObjectIdPin pin,
        IMemoryCache cache,
        ILogger<PrincipalRenameService> logger,
        TimeProvider time)
    {
        _store = store;
        _admins = admins;
        _push = push;
        _audit = audit;
        _ops = ops;
        _streams = streams;
        _slots = slots;
        _pin = pin;
        _cache = cache;
        _logger = logger;
        _time = time;

        var configuredMode = configuration[ModeSetting];
        _mode = ParseMode(configuredMode);
        if (_mode == PrincipalRenameMode.Off && !string.IsNullOrWhiteSpace(configuredMode)
            && !configuredMode.Trim().Equals(nameof(PrincipalRenameMode.Off), StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("[PrincipalRename] {Setting} '{Value}' is none of Off, DryRun, On: UPN changes are not followed",
                ModeSetting, configuredMode);
        }
        _tenants = ParseTenants(configuration[TenantsSetting]);
    }

    /// <summary>
    /// Unset means On (the code default). A value that is none of the three turns the feature off: a switch nobody can
    /// read must never start writing.
    /// </summary>
    internal static PrincipalRenameMode ParseMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return PrincipalRenameMode.On;
        return Enum.TryParse<PrincipalRenameMode>(value.Trim(), ignoreCase: true, out var mode)
               && Enum.IsDefined(mode)
               && !int.TryParse(value.Trim(), out _)
            ? mode
            : PrincipalRenameMode.Off;
    }

    internal static HashSet<string> ParseTenants(string? value)
        => (value ?? string.Empty)
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(tenant => tenant.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The mode for a caller from <paramref name="homeTenantId"/>: Off outside the canary list.</summary>
    public PrincipalRenameMode ModeFor(string homeTenantId)
        => _mode == PrincipalRenameMode.Off || (_tenants.Count > 0 && !_tenants.Contains(homeTenantId.Trim().ToLowerInvariant()))
            ? PrincipalRenameMode.Off
            : _mode;

    public async Task<RenameOutcome> FollowAsync(AdminIdentity caller, DateTime? issuedAtUtc)
    {
        // Persons only (I4): an application key is never pinned, compared or moved.
        if (caller.IsApplication)
            return RenameOutcome.None;
        var mode = ModeFor(caller.TenantId);
        if (mode == PrincipalRenameMode.Off)
            return RenameOutcome.None;

        var aliases = await FindAliasesAsync(caller);
        if (aliases.Count == 0)
            return RenameOutcome.None;

        // Several previous UPNs (a binding under one, a member row under another) move one after the other, in a fixed order.
        var outcomes = new List<AliasOutcome>(aliases.Count);
        foreach (var alias in aliases)
            outcomes.Add(await FollowAliasAsync(caller, alias, issuedAtUtc, mode == PrincipalRenameMode.DryRun));
        return new RenameOutcome(outcomes);
    }

    /// <summary>The UPNs other than the token's under which the caller's (tid, oid) is anchored (I1).</summary>
    private async Task<IReadOnlyList<string>> FindAliasesAsync(AdminIdentity caller)
    {
        var bindings = await _store.FindBindingAnchorsAsync(caller.TenantId, caller.ObjectId);
        var members = await _store.FindMemberAnchorsAsync(caller.TenantId, caller.ObjectId);
        return bindings.Concat(members)
            .Select(row => row.RowKey.ToLowerInvariant())
            .Where(upn => !Constants.PrincipalKeys.IsApplication(upn) && upn != caller.Upn)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(upn => upn, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<AliasOutcome> FollowAliasAsync(AdminIdentity caller, string previousUpn, DateTime? issuedAtUtc, bool dryRun)
    {
        var move = new AliasMove(caller, previousUpn, _time.GetUtcNow());

        // Fresh reads: the anchor scan only said where to look.
        var bindingA = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, previousUpn);
        var memberA = await _store.GetAsync(RenameTable.TenantAdmins, caller.TenantId, previousUpn);
        var crossAnchored = bindingA != null && IsAnchorOf(bindingA, caller);
        var memberAnchored = memberA != null && RenameRows.SameId(RenameRows.Text(memberA, RenameRows.ObjectId), caller.ObjectId);
        if (!crossAnchored && !memberAnchored)
            return move.Outcome(RenameStatus.NothingToMove);

        // The brake (I5): the previous UPN received a move itself at R, so a token older than R + 1 h may predate that
        // move and would carry the account straight back.
        var lastMove = Latest(
            crossAnchored ? RenameRows.Utc(bindingA!, RenameRows.RenamedAt) : null,
            memberAnchored ? RenameRows.Utc(memberA!, RenameRows.RenamedAt) : null);
        if (lastMove.HasValue && (!issuedAtUtc.HasValue || issuedAtUtc.Value < lastMove.Value + BrakeWindow))
        {
            _logger.LogInformation(
                "[PrincipalRename] {PreviousUpn} -> {Upn} in tenant {TenantId} braked: token issued {IssuedAt:o}, previous move {LastMove:o}",
                previousUpn, caller.Upn, caller.TenantId, issuedAtUtc, lastMove);
            return move.Outcome(RenameStatus.Braked);
        }
        move.RepeatedMove = lastMove.HasValue && move.Now.UtcDateTime - lastMove.Value < RepeatWindow;

        // The cross-tenant rows before the new UPN's binding: a concurrent run of this account creates that binding
        // before it moves any row, so in this order V2 never mistakes the other run's moved rows for the new UPN's own.
        var cross = crossAnchored ? await ReadCrossRowsAsync(previousUpn, caller.Upn) : null;
        var bindingN = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, caller.Upn);

        // V1: the new UPN's binding, if any, is homed in the caller's tenant and unpinned or the caller's.
        if (bindingN != null && !AdmitsCaller(bindingN, caller))
            return await RefuseAsync(move, "TargetBoundToOtherIdentity", BindingFacts(bindingN), throttle: true, dryRun);

        // V2: a binding the move creates would unlock whatever cross-tenant rows the new UPN already holds.
        if (cross != null && bindingN == null && cross.TargetHasAny)
            return await RefuseAsync(move, "TargetHoldsCrossTenantRows", cross.TargetFacts(), throttle: true, dryRun);
        var memberN = memberAnchored ? await _store.GetAsync(RenameTable.TenantAdmins, caller.TenantId, caller.Upn) : null;

        if (dryRun)
            return await ReportDryRunAsync(move, crossAnchored, bindingN, cross, memberAnchored ? memberA : null, memberN);

        try
        {
            return await MoveAsync(move, crossAnchored, bindingA, bindingN, cross, memberAnchored ? memberA : null, memberN);
        }
        finally
        {
            // Whatever moved, this instance forgets both UPNs now; the others follow within the cache TTL (D-130).
            PrincipalCacheKeys.Forget(_cache, caller.TenantId, previousUpn);
            PrincipalCacheKeys.Forget(_cache, caller.TenantId, caller.Upn);
            _slots.Invalidate(caller.TenantId);
        }
    }

    /// <summary>Steps 1 to 9 of the move; nothing before this point has written anything.</summary>
    private async Task<AliasOutcome> MoveAsync(AliasMove move, bool crossAnchored, TableEntity? bindingA, TableEntity? bindingN,
        CrossRows? cross, TableEntity? memberA, TableEntity? memberN)
    {
        var caller = move.Caller;
        var memberAnchored = memberA != null;

        // 1. The new UPN's binding first; the previous one stays until the end.
        if (crossAnchored && !await ClaimBindingAsync(move, bindingA!, bindingN))
            return await RefuseAsync(move, "TargetBoundToOtherIdentity",
                BindingFacts(await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, caller.Upn)),
                throttle: true);

        // 2. Rows whose previous and new key share a partition: one transaction each.
        if (crossAnchored)
        {
            await MoveInPartitionAsync(move, RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, cross!.GlobalAdminA, cross.GlobalAdminN);
            await MoveInPartitionAsync(move, RenameTable.McpUsers, McpUserEntity.Partition, cross.McpUserA, cross.McpUserN);
        }
        if (memberAnchored)
            await MoveMemberAsync(move, memberA!, memberN);

        // 3. Rows partitioned by the UPN: delete first, then re-create.
        if (crossAnchored)
        {
            foreach (var row in cross!.DelegationsA)
                await MoveAcrossPartitionsAsync(move, RenameTable.DelegatedAdmins, row, cross.DelegationN(row.RowKey));
            foreach (var row in cross.GroupsA)
                await MoveAcrossPartitionsAsync(move, RenameTable.TenantGroupAssignments, row, cross.GroupN(row.RowKey));
        }

        // 4. Push devices name their owner by UPN for the eligibility check.
        move.PushDevices = await RewritePushOwnersAsync(move, dryRun: false);

        // 5. The previous binding last, and only once nothing cross-tenant is left behind it: it is what lets the next
        // request resume an interrupted move.
        string? refusal = null;
        if (crossAnchored && !move.CrossTenantRowsLeft)
        {
            var deleted = await _store.DeleteAsync(RenameTable.IdentityBindings, bindingA!);
            if (deleted == RowWriteResult.Done)
            {
                (move.BindingCreated ? move.Moved : move.Merged).Add(nameof(RenameTable.IdentityBindings));
                await AuditAsync(caller.TenantId, AuditEntityTypes.AdminIdentityBinding, move, merged: !move.BindingCreated);
            }
            else if (deleted == RowWriteResult.Changed)
            {
                // An operator rebound the previous UPN during the move: stop, delete nothing more.
                refusal = "BindingChangedDuringMove";
            }
        }

        await FinishAsync(move);
        if (refusal != null)
        {
            var current = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, move.PreviousUpn);
            return await RefuseAsync(move, refusal, BindingFacts(current), throttle: false);
        }
        var status = move.Kept.Count > 0 || move.Left.Count > 0
            ? RenameStatus.Incomplete
            : move.Changed ? RenameStatus.Moved : RenameStatus.NothingToMove;
        return move.Outcome(status);
    }

    /// <summary>
    /// Step 1: the new UPN gets the previous binding (a raw copy, stamped for the brake), or its existing binding is
    /// claimed (pinned if unpinned, stamped). False when, read again after a race, it belongs to another identity.
    /// </summary>
    private async Task<bool> ClaimBindingAsync(AliasMove move, TableEntity bindingA, TableEntity? bindingN)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (bindingN == null)
            {
                var copy = RenameRows.Copy(bindingA, AdminIdentityBindingEntity.Partition, move.Upn, move.Upn, move.PreviousUpn, move.Now);
                if (await _store.InsertAsync(RenameTable.IdentityBindings, copy) == RowWriteResult.Done)
                {
                    move.BindingCreated = true;
                    return true;
                }
            }
            else
            {
                if (!AdmitsCaller(bindingN, move.Caller))
                    return false;
                if (await _store.MergeAsync(RenameTable.IdentityBindings, Claim(bindingN, move)) == RowWriteResult.Done)
                    return true;
            }
            bindingN = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, move.Upn);
        }
        throw new InvalidOperationException($"The new UPN's identity binding kept changing during the move ({MaxAttempts} attempts).");
    }

    /// <summary>Step 2 for GlobalAdmins and McpUsers: one partition, so delete-and-insert is one transaction.</summary>
    private async Task MoveInPartitionAsync(AliasMove move, RenameTable table, string partition, TableEntity? source, TableEntity? target)
    {
        if (source == null)
            return;
        var label = table.ToString();
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var result = target != null
                ? await _store.DeleteAsync(table, source)
                : await _store.MoveWithinPartitionAsync(table, source,
                    RenameRows.Copy(source, partition, move.Upn, move.Upn, move.PreviousUpn, renamedAt: null));
            if (result == RowWriteResult.Done)
            {
                // Platform roles get no tenant audit entry (their management writes none); the ops event names them.
                move.GlobalAdminRowMoved |= table == RenameTable.GlobalAdmins;
                if (target != null)
                {
                    move.Merged.Add(label);
                    move.LockFell |= FallsLock(source, target);
                }
                else
                {
                    move.Moved.Add(label);
                }
                return;
            }
            if (result == RowWriteResult.Gone)
            {
                move.Vanished.Add(label);
                return;
            }

            // Changed: the edited version moves. Exists: the new UPN's row appeared and wins.
            source = await _store.GetAsync(table, partition, move.PreviousUpn);
            if (source == null)
            {
                move.Vanished.Add(label);
                return;
            }
            target = await _store.GetAsync(table, partition, move.Upn);
        }
        move.Left.Add(label);
        move.CrossTenantRowsLeft = true;
    }

    /// <summary>Step 2 for the member row in the caller's tenant: it moves only while it is still pinned to the account.</summary>
    private async Task MoveMemberAsync(AliasMove move, TableEntity source, TableEntity? target)
    {
        var label = nameof(RenameTable.TenantAdmins);
        var tenantId = move.Caller.TenantId;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            // Added again in between, the row belongs to whoever signs in under that name next.
            if (!RenameRows.SameId(RenameRows.Text(source, RenameRows.ObjectId), move.Caller.ObjectId))
            {
                move.Vanished.Add(label);
                return;
            }

            RowWriteResult result;
            if (target == null)
            {
                result = await _store.MoveWithinPartitionAsync(RenameTable.TenantAdmins, source,
                    RenameRows.Copy(source, tenantId, move.Upn, move.Upn, move.PreviousUpn, move.Now));
                if (result == RowWriteResult.Done)
                {
                    move.Moved.Add(label);
                    await AuditAsync(tenantId, AuditEntityTypes.TenantAdmin, move, merged: false);
                    return;
                }
            }
            else if (MemberObjectIdPin.IsPinnedToOther(RenameRows.Text(target, RenameRows.ObjectId), move.Caller.ObjectId))
            {
                // Never overwrite another account's member row. It may only not have signed in under its own new name
                // yet (a chain or swap of renames); the previous row stays as this account's anchor until then.
                move.Kept.Add(label);
                _pin.Report(tenantId, move.Upn);
                return;
            }
            else
            {
                // The new UPN's row wins. It becomes the account's anchor: pinned, and stamped for the brake.
                result = await _store.MergeAsync(RenameTable.TenantAdmins, Claim(target, move));
                if (result == RowWriteResult.Done)
                {
                    result = await _store.DeleteAsync(RenameTable.TenantAdmins, source);
                    if (result == RowWriteResult.Done)
                    {
                        move.Merged.Add(label);
                        move.LockFell |= FallsLock(source, target);
                        await AuditAsync(tenantId, AuditEntityTypes.TenantAdmin, move, merged: true);
                        return;
                    }
                }
                else if (result == RowWriteResult.Gone)
                {
                    // The new UPN's row went away meanwhile: read again, then the previous row moves.
                    result = RowWriteResult.Changed;
                }
            }

            if (result == RowWriteResult.Gone)
            {
                move.Vanished.Add(label);
                return;
            }
            var reread = await _store.GetAsync(RenameTable.TenantAdmins, tenantId, move.PreviousUpn);
            if (reread == null)
            {
                move.Vanished.Add(label);
                return;
            }
            source = reread;
            target = await _store.GetAsync(RenameTable.TenantAdmins, tenantId, move.Upn);
        }
        move.Left.Add(label);
    }

    /// <summary>
    /// Step 3 for DelegatedAdmins and TenantGroupAssignments (partitioned by the UPN): delete the previous row first,
    /// conditional on what was read, then re-create it. A revoke in between makes the delete answer 404 and nothing is
    /// re-created; of two concurrent runs only one deletes.
    /// </summary>
    private async Task MoveAcrossPartitionsAsync(AliasMove move, RenameTable table, TableEntity source, TableEntity? target)
    {
        var label = $"{table}:{source.RowKey}";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var deleted = await _store.DeleteAsync(table, source);
            if (deleted == RowWriteResult.Gone)
            {
                move.Vanished.Add(label);
                return;
            }
            if (deleted == RowWriteResult.Done)
            {
                var merged = target != null || await RecreateAsync(move, table, source);
                if (merged)
                {
                    move.Merged.Add(label);
                    if (target != null)
                        move.LockFell |= FallsLock(source, target);
                }
                else
                {
                    move.Moved.Add(label);
                }
                await AuditCrossTenantRowAsync(move, table, source, merged);
                return;
            }

            var reread = await _store.GetAsync(table, source.PartitionKey, source.RowKey);
            if (reread == null)
            {
                move.Vanished.Add(label);
                return;
            }
            source = reread;
            target = await _store.GetAsync(table, move.Upn, source.RowKey);
        }
        move.Left.Add(label);
        move.CrossTenantRowsLeft = true;
    }

    /// <summary>
    /// Re-creates a row deleted in step 3 under the new UPN; true when the new UPN's row appeared meanwhile and wins.
    /// Fails closed: if the row cannot be written, it is gone under both UPNs, and the Critical event carries all of it
    /// for a manual restore.
    /// </summary>
    private async Task<bool> RecreateAsync(AliasMove move, RenameTable table, TableEntity deleted)
    {
        var copy = RenameRows.Copy(deleted, move.Upn, deleted.RowKey, move.Upn, move.PreviousUpn, renamedAt: null);
        Exception? failure = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                return await _store.InsertAsync(table, copy) == RowWriteResult.Exists;
            }
            catch (Exception ex)
            {
                failure = ex;
                if (attempt < MaxAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }

        _logger.LogError(failure, "[PrincipalRename] {Table} row {RowKey} of {PreviousUpn} could not be re-created under {Upn}",
            table, deleted.RowKey, move.PreviousUpn, move.Upn);
        await _ops.RecordPrincipalRenameRefusedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
            "RecreateFailed", new { table = table.ToString(), row = RenameRows.Snapshot(deleted) });
        throw new InvalidOperationException($"The {table} row {deleted.RowKey} could not be re-created under the new UPN.", failure);
    }

    /// <summary>Step 4: devices of the account still naming the previous UPN as owner (or, in a dry run, their count).</summary>
    private async Task<int> RewritePushOwnersAsync(AliasMove move, bool dryRun)
    {
        var count = 0;
        foreach (var scope in new[] { NotificationScope.Tenant(move.Caller.TenantId).Key, Constants.Push.PlatformScope })
        {
            foreach (var device in await _push.GetDevicesAsync(scope))
            {
                if (!OwnedUnderPreviousUpn(device, move))
                    continue;
                if (dryRun
                    || await _push.MutateDeviceAsync(scope, device.DeviceId, fresh => OwnedUnderPreviousUpn(fresh, move)
                        ? new Dictionary<string, object?> { [nameof(PushDevice.OwnerUpn)] = move.Upn }
                        : null))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static bool OwnedUnderPreviousUpn(PushDevice device, AliasMove move)
        => RenameRows.SameId(device.OwnerObjectId, move.Caller.ObjectId)
           && RenameRows.SameId(device.OwnerHomeTenantId, move.Caller.TenantId)
           && string.Equals(device.OwnerUpn, move.PreviousUpn, StringComparison.OrdinalIgnoreCase);

    /// <summary>Steps 8 and 9 (the caches, step 7, are forgotten in any case by the caller): live connections, the ops event.</summary>
    private async Task FinishAsync(AliasMove move)
    {
        if (!move.Changed)
            return;

        // Connections negotiated under the previous UPN would otherwise outlive a later revoke under the new one.
        await _streams.CutAsync(move.Caller.TenantId, move.PreviousUpn);
        await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
            dryRun: false, warning: move.GlobalAdminRowMoved || move.LockFell || move.RepeatedMove, move.Summary());
        _logger.LogInformation(
            "[PrincipalRename] Followed {PreviousUpn} -> {Upn} in tenant {TenantId}: moved {Moved}; merged {Merged}; kept {Kept}; left {Left}; push devices {PushDevices}",
            move.PreviousUpn, move.Upn, move.Caller.TenantId, string.Join(",", move.Moved), string.Join(",", move.Merged),
            string.Join(",", move.Kept), string.Join(",", move.Left), move.PushDevices);
    }

    private async Task<AliasOutcome> ReportDryRunAsync(AliasMove move, bool crossAnchored, TableEntity? bindingN, CrossRows? cross,
        TableEntity? memberA, TableEntity? memberN)
    {
        var wouldMove = new List<string>();
        var targetWins = new List<string>();
        var kept = new List<string>();

        void Plan(string label, TableEntity? source, TableEntity? target, bool globalAdmin = false)
        {
            if (source == null)
                return;
            (target == null ? wouldMove : targetWins).Add(label);
            if (target != null)
                move.LockFell |= FallsLock(source, target);
            move.GlobalAdminRowMoved |= globalAdmin;
        }

        if (crossAnchored)
        {
            (bindingN == null ? wouldMove : targetWins).Add(nameof(RenameTable.IdentityBindings));
            Plan(nameof(RenameTable.GlobalAdmins), cross!.GlobalAdminA, cross.GlobalAdminN, globalAdmin: true);
            Plan(nameof(RenameTable.McpUsers), cross.McpUserA, cross.McpUserN);
            foreach (var row in cross.DelegationsA)
                Plan($"{RenameTable.DelegatedAdmins}:{row.RowKey}", row, cross.DelegationN(row.RowKey));
            foreach (var row in cross.GroupsA)
                Plan($"{RenameTable.TenantGroupAssignments}:{row.RowKey}", row, cross.GroupN(row.RowKey));
        }
        if (memberA != null)
        {
            if (memberN != null && MemberObjectIdPin.IsPinnedToOther(RenameRows.Text(memberN, RenameRows.ObjectId), move.Caller.ObjectId))
                kept.Add(nameof(RenameTable.TenantAdmins));
            else
                Plan(nameof(RenameTable.TenantAdmins), memberA, memberN);
        }
        var pushDevices = await RewritePushOwnersAsync(move, dryRun: true);

        if (FirstInWindow($"principal-rename-dryrun:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}"))
        {
            await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
                dryRun: true, warning: move.GlobalAdminRowMoved || move.LockFell || move.RepeatedMove,
                new
                {
                    wouldMove,
                    targetWins,
                    keptForOtherAccount = kept,
                    pushDevices,
                    lockWouldFall = move.LockFell,
                    repeatedMove = move.RepeatedMove,
                });
        }
        return move.Outcome(RenameStatus.DryRun);
    }

    /// <summary>
    /// Refuses the move. For real this is the Critical <c>PrincipalRenameRefused</c>; in a dry run, which never moves
    /// anything, it is part of the dry-run report instead (<c>wouldRefuse</c>, Warning), so a canary phase raises no
    /// Critical alert.
    /// </summary>
    private async Task<AliasOutcome> RefuseAsync(AliasMove move, string reason, object? details, bool throttle, bool dryRun = false)
    {
        _logger.LogWarning("[PrincipalRename] {Mode} following {PreviousUpn} -> {Upn} in tenant {TenantId}: {Reason}",
            dryRun ? "Dry run would refuse" : "Not", move.PreviousUpn, move.Upn, move.Caller.TenantId, reason);
        if (dryRun)
        {
            if (FirstInWindow($"principal-rename-dryrun:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}"))
                await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
                    dryRun: true, warning: true, new { wouldRefuse = reason, details });
        }
        else if (!throttle || FirstInWindow($"principal-rename-refused:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}:{reason}"))
        {
            await _ops.RecordPrincipalRenameRefusedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn, reason, details);
        }
        return move.Outcome(RenameStatus.Refused, reason);
    }

    /// <summary>Audit entry for a moved row: performed by the system, the new UPN as entity, the previous one in the details.</summary>
    private Task AuditAsync(string tenantId, string entityType, AliasMove move, bool merged, string? groupId = null)
    {
        var details = new Dictionary<string, string>
        {
            ["PreviousUpn"] = move.PreviousUpn,
            ["Reason"] = AuditReason,
            ["Result"] = merged ? "MergedIntoExisting" : "Moved",
        };
        if (groupId != null)
            details["GroupId"] = groupId;
        return _audit.LogAuditEntryAsync(tenantId.ToLowerInvariant(), "UPDATE", entityType, move.Upn, AuditPerformer, details);
    }

    /// <summary>A delegation is audited in the managed tenant; a group assignment in every tenant of the group.</summary>
    private async Task AuditCrossTenantRowAsync(AliasMove move, RenameTable table, TableEntity row, bool merged)
    {
        if (table == RenameTable.DelegatedAdmins)
        {
            await AuditAsync(row.RowKey, AuditEntityTypes.DelegatedAdmin, move, merged);
            return;
        }
        foreach (var tenantId in await _admins.GetGroupTenantsAsync(row.RowKey))
            await AuditAsync(tenantId, AuditEntityTypes.DelegatedGroupAccess, move, merged, groupId: row.RowKey);
    }

    private bool FirstInWindow(string key)
    {
        lock (_reportGate)
        {
            if (_cache.TryGetValue(key, out _))
                return false;
            _cache.Set(key, true, ReportWindow);
            return true;
        }
    }

    private async Task<CrossRows> ReadCrossRowsAsync(string previousUpn, string upn)
    {
        var globalAdminA = _store.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, previousUpn);
        var globalAdminN = _store.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, upn);
        var mcpUserA = _store.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, previousUpn);
        var mcpUserN = _store.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, upn);
        var delegationsA = _store.GetPartitionAsync(RenameTable.DelegatedAdmins, previousUpn);
        var delegationsN = _store.GetPartitionAsync(RenameTable.DelegatedAdmins, upn);
        var groupsA = _store.GetPartitionAsync(RenameTable.TenantGroupAssignments, previousUpn);
        var groupsN = _store.GetPartitionAsync(RenameTable.TenantGroupAssignments, upn);
        await Task.WhenAll(globalAdminA, globalAdminN, mcpUserA, mcpUserN, delegationsA, delegationsN, groupsA, groupsN);
        return new CrossRows(
            await globalAdminA, await globalAdminN, await mcpUserA, await mcpUserN,
            await delegationsA, await delegationsN, await groupsA, await groupsN);
    }

    /// <summary>A merge that makes <paramref name="row"/> the account's anchor: pinned if unpinned, stamped for the brake.</summary>
    private static TableEntity Claim(TableEntity row, AliasMove move)
    {
        var claim = RenameRows.Patch(row);
        if (string.IsNullOrEmpty(RenameRows.Text(row, RenameRows.ObjectId)))
        {
            claim[RenameRows.ObjectId] = move.Caller.ObjectId;
            claim[RenameRows.ObjectIdPinnedDate] = move.Now;
        }
        claim[RenameRows.RenamedFrom] = move.PreviousUpn;
        claim[RenameRows.RenamedAt] = move.Now;
        return claim;
    }

    private static bool IsAnchorOf(TableEntity binding, AdminIdentity caller)
        => RenameRows.SameId(RenameRows.Text(binding, RenameRows.TenantId), caller.TenantId)
           && RenameRows.SameId(RenameRows.Text(binding, RenameRows.ObjectId), caller.ObjectId);

    /// <summary>V1: homed in the caller's tenant, and unpinned or pinned to the caller.</summary>
    private static bool AdmitsCaller(TableEntity binding, AdminIdentity caller)
    {
        var objectId = RenameRows.Text(binding, RenameRows.ObjectId);
        return RenameRows.SameId(RenameRows.Text(binding, RenameRows.TenantId), caller.TenantId)
               && (string.IsNullOrEmpty(objectId) || RenameRows.SameId(objectId, caller.ObjectId));
    }

    /// <summary>A disabled row of the previous UPN loses against an enabled one of the new UPN: an explicit deny falls.</summary>
    private static bool FallsLock(TableEntity source, TableEntity target)
        => !RenameRows.Flag(source, RenameRows.IsEnabled) && RenameRows.Flag(target, RenameRows.IsEnabled);

    private static DateTime? Latest(DateTime? first, DateTime? second)
        => first.HasValue && (!second.HasValue || first.Value > second.Value) ? first : second;

    private static object BindingFacts(TableEntity? binding) => binding == null
        ? new { exists = false }
        : new
        {
            exists = true,
            homeTenantId = RenameRows.Text(binding, RenameRows.TenantId),
            pinned = !string.IsNullOrEmpty(RenameRows.Text(binding, RenameRows.ObjectId)),
        };

    private sealed record CrossRows(
        TableEntity? GlobalAdminA,
        TableEntity? GlobalAdminN,
        TableEntity? McpUserA,
        TableEntity? McpUserN,
        IReadOnlyList<TableEntity> DelegationsA,
        IReadOnlyList<TableEntity> DelegationsN,
        IReadOnlyList<TableEntity> GroupsA,
        IReadOnlyList<TableEntity> GroupsN)
    {
        public bool TargetHasAny => GlobalAdminN != null || McpUserN != null || DelegationsN.Count > 0 || GroupsN.Count > 0;

        public TableEntity? DelegationN(string tenantId) => DelegationsN.FirstOrDefault(row => row.RowKey == tenantId);

        public TableEntity? GroupN(string groupId) => GroupsN.FirstOrDefault(row => row.RowKey == groupId);

        public object TargetFacts() => new
        {
            globalAdmin = GlobalAdminN != null,
            mcpUser = McpUserN != null,
            delegations = DelegationsN.Count,
            groupAssignments = GroupsN.Count,
        };
    }

    /// <summary>The state of one previous UPN's move while it runs.</summary>
    private sealed class AliasMove
    {
        public AliasMove(AdminIdentity caller, string previousUpn, DateTimeOffset now)
        {
            Caller = caller;
            PreviousUpn = previousUpn;
            Now = now;
        }

        public AdminIdentity Caller { get; }
        public string PreviousUpn { get; }
        public string Upn => Caller.Upn;
        public DateTimeOffset Now { get; }

        public List<string> Moved { get; } = new();
        public List<string> Merged { get; } = new();
        public List<string> Vanished { get; } = new();
        public List<string> Kept { get; } = new();
        public List<string> Left { get; } = new();
        public int PushDevices { get; set; }
        public bool BindingCreated { get; set; }
        public bool CrossTenantRowsLeft { get; set; }
        public bool GlobalAdminRowMoved { get; set; }
        public bool LockFell { get; set; }
        public bool RepeatedMove { get; set; }

        public bool Changed => Moved.Count > 0 || Merged.Count > 0 || PushDevices > 0;

        public object Summary() => new
        {
            moved = Moved,
            mergedIntoExisting = Merged,
            vanished = Vanished,
            keptForOtherAccount = Kept,
            left = Left,
            pushDevices = PushDevices,
            lockFell = LockFell,
            repeatedMove = RepeatedMove,
        };

        public AliasOutcome Outcome(RenameStatus status, string? reason = null) => new(PreviousUpn, status, reason);
    }
}
