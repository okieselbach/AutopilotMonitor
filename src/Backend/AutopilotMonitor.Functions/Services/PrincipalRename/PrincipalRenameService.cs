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
/// <item>Only rows the account itself held move (D-458). Every run records, for the rows under the token's current UPN,
/// that this account holds them in their current version (<see cref="RenameEvidence"/>), with a token issued at least an
/// hour after the row's last write; a move records it for the copies it writes. A row moves with evidence for exactly its
/// version, when it is disabled (a deny only restricts the account its anchor binds), or when it was last written before
/// evidence existed. Anything else, such as a role granted, changed or enabled again under the old name after the account
/// left it, stays under the previous UPN untouched, and so does the binding guarding it.</item>
/// <item>A new UPN that belongs to another identity, or holds cross-tenant rows a new binding would unlock, refuses the
/// move before anything is written (Critical ops event, no hint to the caller). So does a new UPN whose binding nobody
/// pinned yet when the caller's token does not show a member of the tenant: taking that pin is a first sign-in under
/// the name, and it is for a member (<see cref="AdminIdentityBindingService.CheckAsync"/>).</item>
/// <item>A binding follows a name change only inside one tenant: Microsoft Entra has to assign the previous and the new
/// name to the account's tenant (<see cref="IEntraDomainOwnerLookup"/>). A name of another tenant refuses the move; a
/// name Entra knows no tenant for leaves the cross-tenant rows under the previous UPN for an operator. The member row is
/// the tenant's own and moves regardless.</item>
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

    /// <summary>
    /// A token issued less than this after the previous UPN's own move never moves it again; and a token issued less than
    /// this after a row's last write records no evidence for it (Entra may still issue the previous holder's UPN).
    /// </summary>
    internal static readonly TimeSpan BrakeWindow = TimeSpan.FromHours(1);

    /// <summary>A second move of the same account within this window reports as a Warning.</summary>
    internal static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(24);

    /// <summary>Dry-run reports and refusals: one ops event per account, previous UPN and reason within this window.</summary>
    internal static readonly TimeSpan ReportWindow = TimeSpan.FromHours(1);

    /// <summary>Rows held back for an operator: one report per account and previous UPN within this window.</summary>
    internal static readonly TimeSpan HeldReportWindow = TimeSpan.FromDays(1);

    /// <summary>
    /// Rows last written before this instant move without evidence, as D-456 promised: nothing recorded which account
    /// held a row before the evidence shipped (D-458). Every later write needs evidence.
    /// </summary>
    internal static readonly DateTimeOffset EvidenceRequiredSince = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// How long this instance remembers what Microsoft Entra said about the two names of a UPN change, per account and
    /// name pair. The move runs before the rate limit and looks again with every new token, so the token must not
    /// decide how often Entra is asked.
    /// </summary>
    internal static readonly TimeSpan NameCheckWindow = TimeSpan.FromMinutes(5);

    /// <summary>The same for a check Entra did not answer: the attempt after this one asks again.</summary>
    internal static readonly TimeSpan NameCheckFailureWindow = TimeSpan.FromMinutes(1);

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
    private readonly IEntraDomainOwnerLookup _domainOwners;
    private readonly IMemoryCache _cache;
    private readonly ILogger<PrincipalRenameService> _logger;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _evidenceRequiredSince;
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
        IEntraDomainOwnerLookup domainOwners,
        IMemoryCache cache,
        ILogger<PrincipalRenameService> logger)
        : this(configuration, store, admins, push, audit, ops, streams, slots, pin, domainOwners, cache, logger, TimeProvider.System, EvidenceRequiredSince)
    {
    }

    /// <summary>Test seam: a controllable clock and evidence cut-off.</summary>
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
        IEntraDomainOwnerLookup domainOwners,
        IMemoryCache cache,
        ILogger<PrincipalRenameService> logger,
        TimeProvider time,
        DateTimeOffset evidenceRequiredSince)
    {
        _store = store;
        _admins = admins;
        _push = push;
        _audit = audit;
        _ops = ops;
        _streams = streams;
        _slots = slots;
        _pin = pin;
        _domainOwners = domainOwners;
        _cache = cache;
        _logger = logger;
        _time = time;
        _evidenceRequiredSince = evidenceRequiredSince;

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

    public async Task<RenameOutcome> FollowAsync(AdminIdentity caller)
    {
        // Persons only (I4): an application key is never pinned, compared or moved.
        if (caller.IsApplication || _mode == PrincipalRenameMode.Off)
            return RenameOutcome.None;

        var bindingAnchors = await _store.FindBindingAnchorsAsync(caller.TenantId, caller.ObjectId);
        var memberAnchors = await _store.FindMemberAnchorsAsync(caller.TenantId, caller.ObjectId);

        // Evidence for a later move is recorded in every tenant and in a dry run too: it moves nothing (D-458).
        var confirm = caller.IssuedAtUtc.HasValue && bindingAnchors.Concat(memberAnchors).Any(row => IsCurrent(row, caller));
        var mode = ModeFor(caller.TenantId);
        var aliases = mode == PrincipalRenameMode.Off ? Array.Empty<string>() : Aliases(caller, bindingAnchors, memberAnchors);
        if (!confirm && aliases.Count == 0)
            return RenameOutcome.None;

        var evidence = (await _store.FindEvidenceAsync(caller.TenantId, caller.ObjectId))
            .ToDictionary(row => row.RowKey, StringComparer.Ordinal);
        if (confirm)
            await ConfirmCurrentRowsAsync(caller, bindingAnchors, memberAnchors, evidence);
        if (aliases.Count == 0)
            return RenameOutcome.None;

        // Several previous UPNs (a binding under one, a member row under another) move one after the other, in a fixed order.
        var outcomes = new List<AliasOutcome>(aliases.Count);
        foreach (var alias in aliases)
            outcomes.Add(await FollowAliasAsync(caller, alias, evidence, mode == PrincipalRenameMode.DryRun));
        return new RenameOutcome(outcomes);
    }

    public async Task<int> RemoveStaleEvidenceAsync()
    {
        if (_mode == PrincipalRenameMode.Off)
            return 0;
        var removed = 0;
        foreach (var evidence in await _store.GetPartitionAsync(RenameTable.IdentityBindings, RenameEvidence.Partition))
        {
            var role = RenameEvidence.RoleOf(evidence);
            var row = role is { } named ? await _store.GetAsync(named.Table, named.PartitionKey, named.RowKey) : null;
            if (row != null && RenameEvidence.Matches(evidence, row))
                continue;
            // Conditional on the evidence as read: a run that just recorded newer evidence under this key keeps it.
            if (await _store.DeleteAsync(RenameTable.IdentityBindings, evidence) == RowWriteResult.Done)
                removed++;
        }
        if (removed > 0)
            _logger.LogInformation("[PrincipalRename] Removed {Count} evidence rows whose role row is gone or was written since", removed);
        return removed;
    }

    /// <summary>The UPNs other than the token's under which the caller's (tid, oid) is anchored (I1).</summary>
    private static IReadOnlyList<string> Aliases(AdminIdentity caller, IReadOnlyList<TableEntity> bindings, IReadOnlyList<TableEntity> members)
        => bindings.Concat(members)
            .Select(row => row.RowKey.ToLowerInvariant())
            .Where(upn => !Constants.PrincipalKeys.IsApplication(upn) && upn != caller.Upn)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(upn => upn, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Records the caller as the holder of the rows it is anchored to under its current UPN, in the version they have now:
    /// the member row pinned to it, and the cross-tenant rows behind a binding anchored to it (D-458). Only a token issued
    /// at least <see cref="BrakeWindow"/> after a row's last write counts, because an older token may predate a change of
    /// hands. Disabled rows need no evidence, and a row already proven in this version gets no second record.
    /// </summary>
    private async Task ConfirmCurrentRowsAsync(AdminIdentity caller,
        IReadOnlyList<TableEntity> bindingAnchors, IReadOnlyList<TableEntity> memberAnchors, IReadOnlyDictionary<string, TableEntity> evidence)
    {
        var member = memberAnchors.FirstOrDefault(row => IsCurrent(row, caller));
        if (member != null)
            await ConfirmAsync(RenameTable.TenantAdmins, member, caller, evidence, boundSinceUtc: null);

        var binding = bindingAnchors.FirstOrDefault(row => IsCurrent(row, caller));
        if (binding == null)
            return;
        var boundSince = BoundSince(binding);
        foreach (var (table, row) in (await ReadRowsOfAsync(caller.Upn)).All)
            await ConfirmAsync(table, row, caller, evidence, boundSince);
    }

    private static bool IsCurrent(TableEntity anchor, AdminIdentity caller)
        => string.Equals(anchor.RowKey, caller.Upn, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="boundSinceUtc"/>: for a cross-tenant row, when its binding was created or last rebound. A rebind
    /// counts like a write of every row behind the binding (D-462): evidence from before it is void, and new evidence needs
    /// a token issued the brake window after it.
    /// </summary>
    private async Task ConfirmAsync(RenameTable table, TableEntity row, AdminIdentity caller,
        IReadOnlyDictionary<string, TableEntity> evidence, DateTime? boundSinceUtc)
    {
        if (RenameRows.IsDisabled(row) || RenameEvidence.Proves(evidence, caller.TenantId, caller.ObjectId, table, row, boundSinceUtc))
            return;
        if (row.Timestamp is not { } written || caller.IssuedAtUtc is not { } issuedAtUtc
            || issuedAtUtc < Latest(written.UtcDateTime, boundSinceUtc)!.Value + BrakeWindow)
            return;
        await _store.RecordEvidenceAsync(RenameEvidence.For(caller.TenantId, caller.ObjectId, table, row, _time.GetUtcNow()));
    }

    /// <summary>
    /// A row the move just wrote for the account (a copy of a row it held) is held by the account in exactly that version,
    /// so a later UPN change carries it on without waiting for a new token. Without the version the store hands back, the
    /// copy waits for the account's next token like any other row.
    /// </summary>
    private async Task HoldAsync(AliasMove move, RenameTable table, TableEntity written)
    {
        if (written.ETag == default)
        {
            _logger.LogWarning("[PrincipalRename] The store returned no version for the {Table} copy {PartitionKey}/{RowKey}: no evidence recorded",
                table, written.PartitionKey, written.RowKey);
            return;
        }
        await _store.RecordEvidenceAsync(RenameEvidence.For(move.Caller.TenantId, move.Caller.ObjectId, table, written, move.Now));
    }

    private async Task<AliasOutcome> FollowAliasAsync(AdminIdentity caller, string previousUpn,
        IReadOnlyDictionary<string, TableEntity> evidence, bool dryRun)
    {
        // Fresh reads: the anchor scan only said where to look.
        var bindingA = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, previousUpn);
        var memberA = await _store.GetAsync(RenameTable.TenantAdmins, caller.TenantId, previousUpn);
        var crossAnchored = bindingA != null && IsAnchorOf(bindingA, caller);
        var move = new AliasMove(caller, previousUpn, _time.GetUtcNow(), evidence, crossAnchored ? BoundSince(bindingA!) : null);
        var memberAnchored = memberA != null && RenameRows.SameId(RenameRows.Text(memberA, RenameRows.ObjectId), caller.ObjectId);
        if (!crossAnchored && !memberAnchored)
            return move.Outcome(RenameStatus.NothingToMove);

        // The brake (I5): the previous UPN received a move itself at R, so a token older than R + 1 h may predate that
        // move and would carry the account straight back.
        var lastMove = Latest(
            crossAnchored ? RenameRows.Utc(bindingA!, RenameRows.RenamedAt) : null,
            memberAnchored ? RenameRows.Utc(memberA!, RenameRows.RenamedAt) : null);
        if (lastMove.HasValue && (caller.IssuedAtUtc is not { } issuedAtUtc || issuedAtUtc < lastMove.Value + BrakeWindow))
        {
            _logger.LogInformation(
                "[PrincipalRename] {PreviousUpn} -> {Upn} in tenant {TenantId} braked: token issued {IssuedAt:o}, previous move {LastMove:o}",
                previousUpn, caller.Upn, caller.TenantId, caller.IssuedAtUtc, lastMove);
            return move.Outcome(RenameStatus.Braked);
        }
        move.RepeatedMove = lastMove.HasValue && move.Now.UtcDateTime - lastMove.Value < RepeatWindow;

        // The cross-tenant rows before the new UPN's binding: a concurrent run of this account creates that binding
        // before it moves any row, so in this order V2 never mistakes the other run's moved rows for the new UPN's own.
        var cross = crossAnchored ? await ReadCrossRowsAsync(previousUpn, caller.Upn) : null;

        // Only what the account itself held moves (D-458). The rest stays under the previous UPN untouched, and with it
        // the binding guarding it, so nobody else can use those rows either.
        var crossMoving = cross == null
            ? new List<(RenameTable Table, TableEntity Row)>()
            : cross.A.All.Where(row => Classify(move, row.Table, row.Row)).ToList();
        var memberMoves = memberAnchored && Classify(move, RenameTable.TenantAdmins, memberA!);

        // A binding with no row behind it is a leftover (D-458): it is deleted, never moved. When a move of this account took
        // the rows (a concurrent run before its last step, or one that died there), the delete completes that move.
        if (cross != null && !cross.A.Any && !dryRun)
            await ReleaseBindingAsync(move, bindingA!);

        // A binding follows a name change only inside one tenant, so Microsoft Entra is asked about both names before
        // the new UPN's binding is looked at and before anything is written. The member row is the tenant's own.
        var bindingMoves = crossMoving.Count > 0;
        if (bindingMoves)
        {
            var names = await CheckNamesAsync(caller, previousUpn);
            if (names.Elsewhere is { } elsewhere)
                return await RefuseAsync(move, elsewhere.Reason, elsewhere.Facts, throttle: true, dryRun);
            if (!names.BothInTenant)
            {
                move.HoldBackWithoutTenant(names.WithoutTenant, crossMoving.Select(moving => Label(moving.Table, moving.Row)));
                crossMoving.Clear();
                bindingMoves = false;
            }
        }
        if (!bindingMoves && !memberMoves)
            return await ReportHeldAsync(move, dryRun);

        var bindingN = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, caller.Upn);

        // V1: the new UPN's binding, if any, is homed in the caller's tenant and unpinned or the caller's.
        if (bindingN != null && !AdmitsCaller(bindingN, caller))
            return await RefuseAsync(move, "TargetBoundToOtherIdentity", BindingFacts(bindingN), throttle: true, dryRun);

        // Claiming an unpinned binding of the new UPN is a first sign-in under that name, with the rules of one: never
        // by an account its token does not show to be a member of the tenant, and only with a token issued after the
        // binding's last write (D-462), because an older token may be one its previous holder still has. Nothing moves yet.
        if (bindingMoves && bindingN != null && ExternalCallerWouldPin(bindingN, caller))
            return await RefuseAsync(move, ExternalClaimReason, ExternalClaimFacts(bindingN, caller), throttle: true, dryRun);
        if (bindingMoves && bindingN != null && !TokenMayClaim(bindingN, caller.IssuedAtUtc))
            return AwaitFreshToken(move);

        // V2: a binding the move creates would unlock whatever cross-tenant rows the new UPN already holds.
        if (bindingMoves && bindingN == null && cross!.N.Any)
            return await RefuseAsync(move, "TargetHoldsCrossTenantRows", cross.TargetFacts(), throttle: true, dryRun);
        var memberN = memberMoves ? await _store.GetAsync(RenameTable.TenantAdmins, caller.TenantId, caller.Upn) : null;

        if (dryRun)
            return await ReportDryRunAsync(move, bindingMoves, bindingN, cross, crossMoving, memberMoves ? memberA : null, memberN);

        try
        {
            return await MoveAsync(move, bindingMoves, bindingA, bindingN, cross, crossMoving, memberMoves ? memberA : null, memberN);
        }
        finally
        {
            // Whatever moved, this instance forgets both UPNs now; the others follow within the cache TTL (D-130).
            PrincipalCacheKeys.Forget(_cache, caller.TenantId, previousUpn);
            PrincipalCacheKeys.Forget(_cache, caller.TenantId, caller.Upn);
            _slots.Invalidate(caller.TenantId);
        }
    }

    /// <summary>
    /// What Microsoft Entra says about the previous and the new name, remembered per account and name pair. Names in one
    /// domain are one question. Without an answer nothing can be decided, and since the lookup never throws, this does:
    /// the request goes on with the roles as stored and a later attempt asks again.
    /// </summary>
    private async Task<NameCheck> CheckNamesAsync(AdminIdentity caller, string previousUpn)
    {
        var key = $"principal-rename-names:{caller.TenantId}:{caller.ObjectId}:{previousUpn}:{caller.Upn}";
        if (!_cache.TryGetValue<NameCheck>(key, out var check) || check == null)
        {
            var target = _domainOwners.LookupAsync(caller.Upn);
            var previous = EntraDomainOwnerLookup.DomainOf(previousUpn) is { } domain && domain == EntraDomainOwnerLookup.DomainOf(caller.Upn)
                ? target
                : _domainOwners.LookupAsync(previousUpn);
            check = new NameCheck(caller.TenantId, caller.Upn, await target, previousUpn, await previous);
            _cache.Set(key, check, check.Unanswered ? NameCheckFailureWindow : NameCheckWindow);
        }

        // A name Entra assigns to another tenant settles it, whatever the other question came to.
        if (check.Unanswered && check.Elsewhere == null)
            throw new InvalidOperationException(
                $"Microsoft Entra did not answer which tenant the names of the UPN change {previousUpn} -> {caller.Upn} belong to.");
        return check;
    }

    /// <summary>
    /// Whether a row of the previous UPN moves: it grants nothing (a disabled row only restricts the account its anchor
    /// binds), the account holds evidence for exactly its current version, or it was last written before evidence existed
    /// (D-458). A row that does not move is recorded as held back; one moving by the cut-off is recorded too.
    /// </summary>
    private bool Classify(AliasMove move, RenameTable table, TableEntity row)
    {
        var label = Label(table, row);
        if (RenameRows.IsDisabled(row) || move.Proves(table, row))
            return true;
        if (PredatesEvidence(move, table, row))
        {
            move.PredatesEvidence.Add(label);
            return true;
        }
        move.HoldBack(label, crossTenant: table != RenameTable.TenantAdmins);
        return false;
    }

    /// <summary>Whether a row read again during the move may still move: the same rule as <see cref="Classify"/>.</summary>
    private bool StillMoves(AliasMove move, RenameTable table, TableEntity row)
        => RenameRows.IsDisabled(row) || move.Proves(table, row) || PredatesEvidence(move, table, row);

    /// <summary>
    /// A row last written before evidence existed (D-458). For a cross-tenant row its binding must also be older than that:
    /// a rebind since counts like a write of the row (D-462), whoever the rebind was for.
    /// </summary>
    private bool PredatesEvidence(AliasMove move, RenameTable table, TableEntity row)
        => row.Timestamp is { } written && written < _evidenceRequiredSince
           && (table == RenameTable.TenantAdmins || move.BoundSince is not { } bound || bound < _evidenceRequiredSince.UtcDateTime);

    /// <summary>
    /// Deletes the previous UPN's binding that guards no row, conditional on the version read. When the new UPN's binding
    /// is this account's anchor renamed from the previous UPN, a move of the account took the rows and this delete is its
    /// last step: the run whose delete of the previous binding succeeds audits the binding, here as in step 5, so the
    /// binding is audited once whichever run gets there first.
    /// </summary>
    private async Task ReleaseBindingAsync(AliasMove move, TableEntity bindingA)
    {
        // Read after the cross-tenant rows: a run that moved them created or claimed this binding first.
        var bindingN = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, move.Upn);
        if (await _store.DeleteAsync(RenameTable.IdentityBindings, bindingA) != RowWriteResult.Done)
            return;
        PrincipalCacheKeys.Forget(_cache, move.Caller.TenantId, move.PreviousUpn);

        if (bindingN != null && IsAnchorOf(bindingN, move.Caller)
            && string.Equals(RenameRows.Text(bindingN, RenameRows.RenamedFrom), move.PreviousUpn, StringComparison.OrdinalIgnoreCase))
        {
            // A copy carries the previous binding's BoundDate (a claim keeps the new UPN's own), so the result does not
            // depend on which run created the binding.
            var merged = RenameRows.Utc(bindingN, RenameRows.BoundDate) != RenameRows.Utc(bindingA, RenameRows.BoundDate);
            await AuditAsync(move.Caller.TenantId, AuditEntityTypes.AdminIdentityBinding, move, merged);
            _logger.LogInformation("[PrincipalRename] Completed the move {PreviousUpn} -> {Upn} in tenant {TenantId}: deleted the previous identity binding, its rows were already moved",
                move.PreviousUpn, move.Upn, move.Caller.TenantId);
            return;
        }
        _logger.LogInformation("[PrincipalRename] Released the identity binding of {PreviousUpn} in tenant {TenantId}: it guarded no row",
            move.PreviousUpn, move.Caller.TenantId);
    }

    /// <summary>Nothing moves: the rows under the previous UPN were none of the account's, or there were none (D-458).</summary>
    private async Task<AliasOutcome> ReportHeldAsync(AliasMove move, bool dryRun)
    {
        if (move.Held.Count == 0)
            return move.Outcome(RenameStatus.NothingToMove);
        await RecordHeldAsync(move, dryRun);
        return move.Outcome(RenameStatus.HeldBack);
    }

    /// <summary>
    /// Rows held back for an operator while nothing moved: a Warning log and ops event once a day per account and previous
    /// UPN on this instance, however often the account comes back.
    /// </summary>
    private async Task RecordHeldAsync(AliasMove move, bool dryRun)
    {
        if (move.Held.Count == 0
            || !FirstInWindow($"principal-rename-held:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}", HeldReportWindow))
            return;
        _logger.LogWarning("[PrincipalRename] {PreviousUpn} -> {Upn} in tenant {TenantId}: rows held back for an operator: {Held}; names Microsoft Entra knows no tenant for: {WithoutTenant}",
            move.PreviousUpn, move.Upn, move.Caller.TenantId, string.Join(",", move.Held), string.Join(",", move.WithoutTenant));
        await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
            dryRun, warning: true, move.Summary(), nothingFollowed: move.WhyNothingFollowed());
    }

    /// <summary>Steps 1 to 9 of the move; nothing before this point has written anything but a leftover binding's release.</summary>
    private async Task<AliasOutcome> MoveAsync(AliasMove move, bool bindingMoves, TableEntity? bindingA, TableEntity? bindingN,
        CrossRows? cross, IReadOnlyList<(RenameTable Table, TableEntity Row)> crossMoving, TableEntity? memberA, TableEntity? memberN)
    {
        var caller = move.Caller;

        // 1. The new UPN's binding first, when cross-tenant rows move; the previous one stays until the end.
        if (bindingMoves)
        {
            var claim = await ClaimBindingAsync(move, bindingA!, bindingN);
            if (claim is BindingClaim.OtherIdentity or BindingClaim.ExternalIdentity)
            {
                var claimed = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, caller.Upn);
                return claim == BindingClaim.OtherIdentity
                    ? await RefuseAsync(move, "TargetBoundToOtherIdentity", BindingFacts(claimed), throttle: true)
                    : await RefuseAsync(move, ExternalClaimReason, ExternalClaimFacts(claimed, caller), throttle: true);
            }
            if (claim == BindingClaim.AwaitsFreshToken)
                return AwaitFreshToken(move);
        }

        // 2. Rows whose previous and new key share a partition: one transaction each.
        foreach (var (table, row) in crossMoving.Where(moving => moving.Table is RenameTable.GlobalAdmins or RenameTable.McpUsers))
            await MoveInPartitionAsync(move, table, row, cross!.TargetOf(table, row));
        if (memberA != null)
            await MoveMemberAsync(move, memberA, memberN);

        // 3. Rows partitioned by the UPN: delete first, then re-create.
        foreach (var (table, row) in crossMoving.Where(moving => moving.Table is RenameTable.DelegatedAdmins or RenameTable.TenantGroupAssignments))
            await MoveAcrossPartitionsAsync(move, table, row, cross!.TargetOf(table, row));

        // 4. Push devices name their owner by UPN for the eligibility check.
        move.PushDevices = await RewritePushOwnersAsync(move, dryRun: false);

        // 5. The previous binding last, and only once nothing cross-tenant is left behind it (held back or contended):
        // it is what lets the next request resume an interrupted move, and what keeps held rows from anyone else.
        string? refusal = null;
        var previousBindingDeleted = false;
        if (bindingMoves && !move.CrossTenantRowsLeft)
        {
            var deleted = await _store.DeleteAsync(RenameTable.IdentityBindings, bindingA!);
            if (deleted == RowWriteResult.Done)
            {
                previousBindingDeleted = true;
            }
            else if (deleted == RowWriteResult.Changed)
            {
                // Written during the move. Still the account's anchor: a grant to the previous UPN touched it, and its new
                // row needs it; the next run looks at that row. Anything else is an operator's rebind: stop, delete nothing more.
                var current = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, move.PreviousUpn);
                if (current != null && IsAnchorOf(current, caller))
                    move.Left.Add(nameof(RenameTable.IdentityBindings));
                else if (current != null)
                    refusal = "BindingChangedDuringMove";
            }
        }

        // 6. A binding step 1 created for rows that then all stayed behind (held back on a second look, revoked, contended)
        // guards nothing: it is taken back, conditional on the version this run wrote. A concurrent run of the account
        // that moved the rows claimed it first, and a grant may have stamped it: then it stays. Without that version it is
        // left to the leftover sweep of the maintenance run.
        var takenBack = move.CreatedBinding is { } created && created.ETag != default && !move.CrossTenantRowArrived
            && await _store.DeleteAsync(RenameTable.IdentityBindings, created) == RowWriteResult.Done;

        // The binding moved with its rows, whichever of two concurrent runs moved them: the run that deleted the previous
        // binding reports it, unless nothing arrived under the new UPN and it took the new binding back.
        if (previousBindingDeleted && !takenBack)
        {
            (move.BindingCreated ? move.Moved : move.Merged).Add(nameof(RenameTable.IdentityBindings));
            await AuditAsync(caller.TenantId, AuditEntityTypes.AdminIdentityBinding, move, merged: !move.BindingCreated);
        }

        await FinishAsync(move);
        if (refusal != null)
        {
            var current = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, move.PreviousUpn);
            return await RefuseAsync(move, refusal, BindingFacts(current), throttle: false);
        }
        var status = move.Held.Count > 0
            ? RenameStatus.HeldBack
            : move.Kept.Count > 0 || move.Left.Count > 0
                ? RenameStatus.Incomplete
                : move.Changed ? RenameStatus.Moved : RenameStatus.NothingToMove;
        return move.Outcome(status);
    }

    private enum BindingClaim { Claimed, OtherIdentity, ExternalIdentity, AwaitsFreshToken }

    /// <summary>The refusal of an account that may be external to its tenant and would pin the new UPN's unpinned binding.</summary>
    private const string ExternalClaimReason = "TargetUnpinnedForExternalIdentity";

    /// <summary>
    /// Step 1: the new UPN gets the previous binding (a raw copy, stamped for the brake), or its existing binding is
    /// claimed (pinned if unpinned, stamped). <see cref="BindingClaim.OtherIdentity"/> when, read again after a race, it
    /// belongs to another identity; <see cref="BindingClaim.ExternalIdentity"/> when it is unpinned and the caller's token
    /// does not show a member of the tenant; <see cref="BindingClaim.AwaitsFreshToken"/> when it is unpinned and was
    /// written after the caller's token (D-462). Nothing is written in any of these cases.
    /// </summary>
    private async Task<BindingClaim> ClaimBindingAsync(AliasMove move, TableEntity bindingA, TableEntity? bindingN)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (bindingN == null)
            {
                // The account is pinned to the new UPN as of now: a grant compares the newest sign-in under the UPN with
                // this date, and a sign-in under it from before the move was someone else's (D-458).
                var copy = RenameRows.Copy(bindingA, AdminIdentityBindingEntity.Partition, move.Upn, move.Upn, move.PreviousUpn, move.Now);
                copy[RenameRows.ObjectIdPinnedDate] = move.Now;
                if (await _store.InsertAsync(RenameTable.IdentityBindings, copy) == RowWriteResult.Done)
                {
                    move.CreatedBinding = copy;
                    return BindingClaim.Claimed;
                }
            }
            else
            {
                if (!AdmitsCaller(bindingN, move.Caller))
                    return BindingClaim.OtherIdentity;
                if (ExternalCallerWouldPin(bindingN, move.Caller))
                    return BindingClaim.ExternalIdentity;
                if (!TokenMayClaim(bindingN, move.IssuedAtUtc))
                    return BindingClaim.AwaitsFreshToken;
                if (await _store.MergeAsync(RenameTable.IdentityBindings, Claim(bindingN, move)) == RowWriteResult.Done)
                    return BindingClaim.Claimed;
            }
            bindingN = await _store.GetAsync(RenameTable.IdentityBindings, AdminIdentityBindingEntity.Partition, move.Upn);
        }
        throw new InvalidOperationException($"The new UPN's identity binding kept changing during the move ({MaxAttempts} attempts).");
    }

    /// <summary>Step 2 for GlobalAdmins and McpUsers: one partition, so delete-and-insert is one transaction.</summary>
    private async Task MoveInPartitionAsync(AliasMove move, RenameTable table, TableEntity source, TableEntity? target)
    {
        var label = table.ToString();
        var partition = source.PartitionKey;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var copy = target == null ? RenameRows.Copy(source, partition, move.Upn, move.Upn, move.PreviousUpn, renamedAt: null) : null;
            var result = copy == null
                ? await _store.DeleteAsync(table, source)
                : await _store.MoveWithinPartitionAsync(table, source, copy);
            if (result == RowWriteResult.Done)
            {
                move.CrossTenantRowArrived = true;
                // Platform roles get no tenant audit entry (their management writes none); the ops event names them.
                move.GlobalAdminRowMoved |= table == RenameTable.GlobalAdmins;
                if (copy == null)
                {
                    move.Merged.Add(label);
                    move.LockFell |= FallsLock(source, target!);
                }
                else
                {
                    move.Moved.Add(label);
                    await HoldAsync(move, table, copy);
                }
                return;
            }
            if (result == RowWriteResult.Gone)
            {
                move.Vanished.Add(label);
                return;
            }

            // Changed: the edited version moves if it still may. Exists: the new UPN's row appeared and wins.
            var reread = await _store.GetAsync(table, partition, move.PreviousUpn);
            if (reread == null)
            {
                move.Vanished.Add(label);
                return;
            }
            if (!StillMoves(move, table, reread))
            {
                move.HoldBack(label, crossTenant: true);
                return;
            }
            source = reread;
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
            // Changed in between, the row is no longer what the account held.
            if (!StillMoves(move, RenameTable.TenantAdmins, source))
            {
                move.HoldBack(label, crossTenant: false);
                return;
            }

            RowWriteResult result;
            if (target == null)
            {
                var copy = RenameRows.Copy(source, tenantId, move.Upn, move.Upn, move.PreviousUpn, move.Now);
                result = await _store.MoveWithinPartitionAsync(RenameTable.TenantAdmins, source, copy);
                if (result == RowWriteResult.Done)
                {
                    move.Moved.Add(label);
                    await AuditAsync(tenantId, AuditEntityTypes.TenantAdmin, move, merged: false);
                    await HoldAsync(move, RenameTable.TenantAdmins, copy);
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
        var label = Label(table, source);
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
                move.CrossTenantRowArrived = true;
                var written = target == null ? await RecreateAsync(move, table, source) : null;
                if (written == null)
                {
                    move.Merged.Add(label);
                    if (target != null)
                        move.LockFell |= FallsLock(source, target);
                }
                else
                {
                    move.Moved.Add(label);
                }
                await AuditCrossTenantRowAsync(move, table, source, merged: written == null);
                if (written != null)
                    await HoldAsync(move, table, written);
                return;
            }

            var reread = await _store.GetAsync(table, source.PartitionKey, source.RowKey);
            if (reread == null)
            {
                move.Vanished.Add(label);
                return;
            }
            if (!StillMoves(move, table, reread))
            {
                move.HoldBack(label, crossTenant: true);
                return;
            }
            source = reread;
            target = await _store.GetAsync(table, move.Upn, source.RowKey);
        }
        move.Left.Add(label);
        move.CrossTenantRowsLeft = true;
    }

    /// <summary>
    /// Re-creates a row deleted in step 3 under the new UPN and returns the copy as written; null when the new UPN's row
    /// appeared meanwhile and wins. Fails closed: if the row cannot be written, it is gone under both UPNs, and the
    /// Critical event carries all of it for a manual restore.
    /// </summary>
    private async Task<TableEntity?> RecreateAsync(AliasMove move, RenameTable table, TableEntity deleted)
    {
        var copy = RenameRows.Copy(deleted, move.Upn, deleted.RowKey, move.Upn, move.PreviousUpn, renamedAt: null);
        Exception? failure = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                return await _store.InsertAsync(table, copy) == RowWriteResult.Exists ? null : copy;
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
        {
            // Every row was held back on a second look (changed meanwhile): nothing moved, but an operator still has to know.
            await RecordHeldAsync(move, dryRun: false);
            return;
        }

        // Connections negotiated under the previous UPN would otherwise outlive a later revoke under the new one.
        await _streams.CutAsync(move.Caller.TenantId, move.PreviousUpn);
        await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
            dryRun: false, warning: move.NeedsAttention, move.Summary());
        _logger.LogInformation(
            "[PrincipalRename] Followed {PreviousUpn} -> {Upn} in tenant {TenantId}: moved {Moved}; merged {Merged}; kept {Kept}; left {Left}; held back {Held}; push devices {PushDevices}",
            move.PreviousUpn, move.Upn, move.Caller.TenantId, string.Join(",", move.Moved), string.Join(",", move.Merged),
            string.Join(",", move.Kept), string.Join(",", move.Left), string.Join(",", move.Held), move.PushDevices);
    }

    private async Task<AliasOutcome> ReportDryRunAsync(AliasMove move, bool bindingMoves, TableEntity? bindingN, CrossRows? cross,
        IReadOnlyList<(RenameTable Table, TableEntity Row)> crossMoving, TableEntity? memberA, TableEntity? memberN)
    {
        var wouldMove = new List<string>();
        var targetWins = new List<string>();
        var kept = new List<string>();

        void Plan(string label, TableEntity source, TableEntity? target, bool globalAdmin = false)
        {
            (target == null ? wouldMove : targetWins).Add(label);
            if (target != null)
                move.LockFell |= FallsLock(source, target);
            move.GlobalAdminRowMoved |= globalAdmin;
        }

        if (bindingMoves)
        {
            (bindingN == null ? wouldMove : targetWins).Add(nameof(RenameTable.IdentityBindings));
            foreach (var (table, row) in crossMoving)
                Plan(Label(table, row), row, cross!.TargetOf(table, row), globalAdmin: table == RenameTable.GlobalAdmins);
        }
        if (memberA != null)
        {
            if (memberN != null && MemberObjectIdPin.IsPinnedToOther(RenameRows.Text(memberN, RenameRows.ObjectId), move.Caller.ObjectId))
                kept.Add(nameof(RenameTable.TenantAdmins));
            else
                Plan(nameof(RenameTable.TenantAdmins), memberA, memberN);
        }
        var pushDevices = await RewritePushOwnersAsync(move, dryRun: true);

        if (FirstInWindow($"principal-rename-dryrun:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}", ReportWindow))
        {
            await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
                dryRun: true, warning: move.NeedsAttention,
                new
                {
                    wouldMove,
                    targetWins,
                    keptForOtherAccount = kept,
                    heldBack = move.Held,
                    withoutTenant = move.WithoutTenant,
                    predatesEvidence = move.PredatesEvidence,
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
            if (FirstInWindow($"principal-rename-dryrun:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}", ReportWindow))
                await _ops.RecordPrincipalRenamedAsync(move.Caller.TenantId, move.Caller.ObjectId, move.PreviousUpn, move.Upn,
                    dryRun: true, warning: true, new { wouldRefuse = reason, details });
        }
        else if (!throttle || FirstInWindow($"principal-rename-refused:{move.Caller.TenantId}:{move.Caller.ObjectId}:{move.PreviousUpn}:{reason}", ReportWindow))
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

    private bool FirstInWindow(string key, TimeSpan window)
    {
        lock (_reportGate)
        {
            if (_cache.TryGetValue(key, out _))
                return false;
            _cache.Set(key, true, window);
            return true;
        }
    }

    /// <summary>The cross-tenant rows of the previous and the new UPN, read together.</summary>
    private async Task<CrossRows> ReadCrossRowsAsync(string previousUpn, string upn)
    {
        var previous = ReadRowsOfAsync(previousUpn);
        var current = ReadRowsOfAsync(upn);
        await Task.WhenAll(previous, current);
        return new CrossRows(await previous, await current);
    }

    private async Task<UpnRows> ReadRowsOfAsync(string upn)
    {
        var globalAdmin = _store.GetAsync(RenameTable.GlobalAdmins, GlobalAdminEntity.Partition, upn);
        var mcpUser = _store.GetAsync(RenameTable.McpUsers, McpUserEntity.Partition, upn);
        var delegations = _store.GetPartitionAsync(RenameTable.DelegatedAdmins, upn);
        var groups = _store.GetPartitionAsync(RenameTable.TenantGroupAssignments, upn);
        await Task.WhenAll(globalAdmin, mcpUser, delegations, groups);
        return new UpnRows(await globalAdmin, await mcpUser, await delegations, await groups);
    }

    /// <summary>A merge that makes <paramref name="row"/> the account's anchor: pinned if unpinned, stamped for the brake.</summary>
    private static TableEntity Claim(TableEntity row, AliasMove move)
    {
        var claim = RenameRows.Patch(row);
        if (!IsPinned(row))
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

    /// <summary>
    /// Whether the token may claim the new UPN's binding: one pinned already (to the caller, V1 checked that) always, an
    /// unpinned one only when the token was issued after its last write (D-462).
    /// </summary>
    private static bool TokenMayClaim(TableEntity binding, DateTime? issuedAtUtc)
        => IsPinned(binding) || TokenFreshness.IssuedAfter(issuedAtUtc, binding.Timestamp);

    /// <summary>
    /// Whether claiming the new UPN's binding would hand its first pin to an account its token does not show to be a
    /// member of the tenant. That pin is for a member, here as at a first sign-in
    /// (<see cref="AdminIdentityBindingService.CheckAsync"/>).
    /// </summary>
    private static bool ExternalCallerWouldPin(TableEntity binding, AdminIdentity caller)
        => caller.MayBeExternal && !IsPinned(binding);

    private static bool IsPinned(TableEntity row) => !string.IsNullOrEmpty(RenameRows.Text(row, RenameRows.ObjectId));

    /// <summary>When a binding was created or last rebound (its BoundDate column), UTC; null when it carries none.</summary>
    private static DateTime? BoundSince(TableEntity binding) => RenameRows.Utc(binding, RenameRows.BoundDate);

    /// <summary>
    /// The new UPN's binding was granted or rebound after the token was issued: the move waits for the account's next
    /// token, which moves it. Not a refusal: no ops event, an Information log.
    /// </summary>
    private AliasOutcome AwaitFreshToken(AliasMove move)
    {
        _logger.LogInformation(
            "[PrincipalRename] {PreviousUpn} -> {Upn} in tenant {TenantId} waits for a newer token: the new UPN's binding is unpinned and was written after token issue {IssuedAt:o}",
            move.PreviousUpn, move.Upn, move.Caller.TenantId, move.IssuedAtUtc);
        return move.Outcome(RenameStatus.AwaitsFreshToken);
    }

    /// <summary>V1: homed in the caller's tenant, and unpinned or pinned to the caller.</summary>
    private static bool AdmitsCaller(TableEntity binding, AdminIdentity caller)
    {
        var objectId = RenameRows.Text(binding, RenameRows.ObjectId);
        return RenameRows.SameId(RenameRows.Text(binding, RenameRows.TenantId), caller.TenantId)
               && (string.IsNullOrEmpty(objectId) || RenameRows.SameId(objectId, caller.ObjectId));
    }

    /// <summary>A disabled row of the previous UPN loses against an enabled one of the new UPN: an explicit deny falls.</summary>
    private static bool FallsLock(TableEntity source, TableEntity target)
        => RenameRows.IsDisabled(source) && !RenameRows.IsDisabled(target);

    private static DateTime? Latest(DateTime? first, DateTime? second)
        => first.HasValue && (!second.HasValue || first.Value > second.Value) ? first : second;

    /// <summary>How a row is named in reports: the table, and for the rows partitioned by the UPN also its key.</summary>
    private static string Label(RenameTable table, TableEntity row)
        => table is RenameTable.DelegatedAdmins or RenameTable.TenantGroupAssignments ? $"{table}:{row.RowKey}" : table.ToString();

    private static object BindingFacts(TableEntity? binding) => binding == null
        ? new { exists = false }
        : new
        {
            exists = true,
            homeTenantId = RenameRows.Text(binding, RenameRows.TenantId),
            pinned = IsPinned(binding),
        };

    /// <summary>
    /// The facts of a refused claim by an account that may be external: the binding, and what in the caller's token said
    /// so (<see cref="TokenFacts.ExternalSignal"/>), the way the Warning <c>[IdentityBinding] EXTERNAL IDENTITY</c> names it.
    /// </summary>
    private static object ExternalClaimFacts(TableEntity? binding, AdminIdentity caller) => new
    {
        binding = BindingFacts(binding),
        externalSignal = caller.Token?.ExternalSignal,
    };

    /// <summary>
    /// What Microsoft Entra says about the new and the previous name of a UPN change, for the tenant the account lives
    /// in. An answer nobody filled in is no answer, so it never reads as "both in the tenant".
    /// </summary>
    private sealed record NameCheck(string TenantId, string Upn, EntraDomainOwner Target, string PreviousUpn, EntraDomainOwner Previous)
    {
        /// <summary>Entra assigns both names to the account's tenant: the only case in which a binding follows.</summary>
        public bool BothInTenant => Target.Names(TenantId) && Previous.Names(TenantId);

        public bool Unanswered => Target.Answer == EntraDomainOwnerAnswer.NoAnswer || Previous.Answer == EntraDomainOwnerAnswer.NoAnswer;

        /// <summary>The refusal when Entra assigns a name to another tenant, the new name first; null when it does not.</summary>
        public (string Reason, object Facts)? Elsewhere
            => IsElsewhere(Target) ? ("TargetNameInOtherTenant", new { name = Upn, entraTenantId = Target.TenantId })
                : IsElsewhere(Previous) ? ("PreviousNameInOtherTenant", new { name = PreviousUpn, entraTenantId = Previous.TenantId })
                : null;

        /// <summary>The names Entra knows no tenant for.</summary>
        public IEnumerable<string> WithoutTenant
        {
            get
            {
                if (Target.Answer == EntraDomainOwnerAnswer.NoTenant)
                    yield return Upn;
                if (Previous.Answer == EntraDomainOwnerAnswer.NoTenant)
                    yield return PreviousUpn;
            }
        }

        private bool IsElsewhere(EntraDomainOwner owner) => owner.Answer == EntraDomainOwnerAnswer.Tenant && !owner.Names(TenantId);
    }

    /// <summary>The cross-tenant rows of one UPN.</summary>
    private sealed record UpnRows(
        TableEntity? GlobalAdmin,
        TableEntity? McpUser,
        IReadOnlyList<TableEntity> Delegations,
        IReadOnlyList<TableEntity> Groups)
    {
        public bool Any => GlobalAdmin != null || McpUser != null || Delegations.Count > 0 || Groups.Count > 0;

        public IEnumerable<(RenameTable Table, TableEntity Row)> All
        {
            get
            {
                if (GlobalAdmin != null)
                    yield return (RenameTable.GlobalAdmins, GlobalAdmin);
                if (McpUser != null)
                    yield return (RenameTable.McpUsers, McpUser);
                foreach (var row in Delegations)
                    yield return (RenameTable.DelegatedAdmins, row);
                foreach (var row in Groups)
                    yield return (RenameTable.TenantGroupAssignments, row);
            }
        }
    }

    /// <summary>The cross-tenant rows of the previous UPN (<see cref="A"/>) and of the new one (<see cref="N"/>).</summary>
    private sealed record CrossRows(UpnRows A, UpnRows N)
    {
        /// <summary>The new UPN's row in the place a previous row would move to, if it has one.</summary>
        public TableEntity? TargetOf(RenameTable table, TableEntity source) => table switch
        {
            RenameTable.GlobalAdmins => N.GlobalAdmin,
            RenameTable.McpUsers => N.McpUser,
            RenameTable.DelegatedAdmins => N.Delegations.FirstOrDefault(row => row.RowKey == source.RowKey),
            RenameTable.TenantGroupAssignments => N.Groups.FirstOrDefault(row => row.RowKey == source.RowKey),
            _ => null,
        };

        public object TargetFacts() => new
        {
            globalAdmin = N.GlobalAdmin != null,
            mcpUser = N.McpUser != null,
            delegations = N.Delegations.Count,
            groupAssignments = N.Groups.Count,
        };
    }

    /// <summary>The state of one previous UPN's move while it runs.</summary>
    private sealed class AliasMove
    {
        private readonly IReadOnlyDictionary<string, TableEntity> _evidence;

        public AliasMove(AdminIdentity caller, string previousUpn, DateTimeOffset now, IReadOnlyDictionary<string, TableEntity> evidence,
            DateTime? boundSince)
        {
            Caller = caller;
            PreviousUpn = previousUpn;
            Now = now;
            _evidence = evidence;
            BoundSince = boundSince;
        }

        public AdminIdentity Caller { get; }
        public string PreviousUpn { get; }
        public string Upn => Caller.Upn;
        public DateTimeOffset Now { get; }

        /// <summary>The token's <c>iat</c>, UTC.</summary>
        public DateTime? IssuedAtUtc => Caller.IssuedAtUtc;

        /// <summary>When the previous UPN's binding was created or last rebound (UTC); null when the account holds no binding there.</summary>
        public DateTime? BoundSince { get; }

        /// <summary>
        /// The account holds evidence for exactly this version of the row (D-458); for a cross-tenant row recorded since its
        /// binding was last rebound (D-462).
        /// </summary>
        public bool Proves(RenameTable table, TableEntity row)
            => RenameEvidence.Proves(_evidence, Caller.TenantId, Caller.ObjectId, table, row,
                table == RenameTable.TenantAdmins ? null : BoundSince);

        public List<string> Moved { get; } = new();
        public List<string> Merged { get; } = new();
        public List<string> Vanished { get; } = new();
        public List<string> Kept { get; } = new();
        public List<string> Left { get; } = new();

        /// <summary>Rows the account never held as they are now: they stay under the previous UPN for an operator (D-458).</summary>
        public List<string> Held { get; } = new();

        /// <summary>Rows that move only because they were last written before evidence existed (D-458).</summary>
        public List<string> PredatesEvidence { get; } = new();

        /// <summary>The names of the change Microsoft Entra knows no tenant for; with one, no cross-tenant row follows.</summary>
        public List<string> WithoutTenant { get; } = new();

        public int PushDevices { get; set; }
        /// <summary>The new UPN's binding as step 1 inserted it; null when the new UPN had one already.</summary>
        public TableEntity? CreatedBinding { get; set; }

        public bool BindingCreated => CreatedBinding != null;

        /// <summary>At least one cross-tenant row now stands under the new UPN (moved, or merged into its own).</summary>
        public bool CrossTenantRowArrived { get; set; }

        public bool CrossTenantRowsLeft { get; set; }
        public bool GlobalAdminRowMoved { get; set; }
        public bool LockFell { get; set; }
        public bool RepeatedMove { get; set; }

        public bool Changed => Moved.Count > 0 || Merged.Count > 0 || PushDevices > 0;

        /// <summary>
        /// The report is a Warning: a platform role moved, a lock fell, the account moved twice within a day, rows were held
        /// back, or rows moved only because they predate the evidence.
        /// </summary>
        public bool NeedsAttention => GlobalAdminRowMoved || LockFell || RepeatedMove || Held.Count > 0 || PredatesEvidence.Count > 0;

        /// <summary>Records a row that stays; a cross-tenant one keeps the previous binding in place.</summary>
        public void HoldBack(string label, bool crossTenant)
        {
            Held.Add(label);
            CrossTenantRowsLeft |= crossTenant;
        }

        /// <summary>
        /// Entra knows no tenant for <paramref name="names"/>: the cross-tenant rows that would have moved stay for an
        /// operator, and none of them counts as moved by the evidence cut-off.
        /// </summary>
        public void HoldBackWithoutTenant(IEnumerable<string> names, IEnumerable<string> crossTenantRows)
        {
            WithoutTenant.AddRange(names);
            foreach (var label in crossTenantRows)
            {
                PredatesEvidence.Remove(label);
                HoldBack(label, crossTenant: true);
            }
        }

        /// <summary>Why the rows under the previous UPN stay, for the report an operator reads when nothing moved.</summary>
        public string WhyNothingFollowed() => WithoutTenant.Count > 0
            ? $"Microsoft Entra knows no tenant for {string.Join(" and ", WithoutTenant)}; the rows under {PreviousUpn} stay for an operator"
            : $"the rows under {PreviousUpn} were granted or changed after the account last held them; they stay for an operator";

        public object Summary() => new
        {
            moved = Moved,
            mergedIntoExisting = Merged,
            vanished = Vanished,
            keptForOtherAccount = Kept,
            left = Left,
            heldBack = Held,
            withoutTenant = WithoutTenant,
            predatesEvidence = PredatesEvidence,
            pushDevices = PushDevices,
            lockFell = LockFell,
            repeatedMove = RepeatedMove,
        };

        public AliasOutcome Outcome(RenameStatus status, string? reason = null) => new(PreviousUpn, status, reason);
    }
}
