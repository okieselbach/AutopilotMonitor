using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Security;

/// <summary>
/// The member half of the identity anchor (D-456): a TenantAdmins row belongs to the account that first
/// signed in under its UPN in the row's own tenant; its Entra object id is pinned then, like an identity
/// binding's (D-122). A row pinned to another account (a re-created account, a reassigned UPN) confers
/// nothing on the caller while <see cref="Enforce"/> is on. With it off (shadow mode,
/// <c>MemberObjectIdPin__Enforce=false</c>) the row still counts and the mismatch is only reported.
/// Every reader that grants from a member row asks <see cref="Admits"/>, so the rule and its switch live
/// in one place.
/// </summary>
public class MemberObjectIdPin
{
    /// <summary>App setting <c>MemberObjectIdPin__Enforce</c>; on unless set to false.</summary>
    public const string EnforceSetting = "MemberObjectIdPin:Enforce";

    /// <summary>One report per tenant, UPN and instance within this window.</summary>
    internal static readonly TimeSpan ReportWindow = TimeSpan.FromDays(1);

    // Lazy: the ops-event writer reaches the push sender, whose eligibility check asks this class.
    private readonly Lazy<OpsEventService>? _opsEvents;
    private readonly IMemoryCache? _cache;
    private readonly ILogger<MemberObjectIdPin>? _logger;

    public MemberObjectIdPin(IConfiguration configuration, Lazy<OpsEventService> opsEvents, IMemoryCache cache,
        ILogger<MemberObjectIdPin> logger)
    {
        Enforce = configuration.GetValue(EnforceSetting, true);
        _opsEvents = opsEvents;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>Test seam: a fixed mode that reports nothing.</summary>
    internal MemberObjectIdPin(bool enforce)
    {
        Enforce = enforce;
    }

    /// <summary>True: a row pinned to another account confers nothing. False: shadow mode.</summary>
    public bool Enforce { get; }

    /// <summary>The row carries an object id and it is not the caller's.</summary>
    public static bool IsPinnedToOther(string? storedObjectId, string? callerObjectId)
        => !string.IsNullOrEmpty(storedObjectId)
           && !string.Equals(storedObjectId, callerObjectId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a member row pinned to <paramref name="storedObjectId"/> may confer its role on the caller
    /// with <paramref name="callerObjectId"/>. An unpinned row or the caller's own pin admits. Another
    /// account's pin is reported (at most once per tenant, UPN and day on this instance) and admits only in
    /// shadow mode.
    /// </summary>
    public virtual bool Admits(string tenantId, string upn, string? storedObjectId, string? callerObjectId)
    {
        if (!IsPinnedToOther(storedObjectId, callerObjectId))
            return true;
        Report(tenantId, upn);
        return !Enforce;
    }

    /// <summary>
    /// The member row exists and <see cref="Admits"/> the caller. Without a policy (a service built by an
    /// older constructor) any row counts, the rule before D-456.
    /// </summary>
    public static bool RowCounts(MemberObjectIdPin? pin, TenantMember? member, string tenantId, string upn, string? callerObjectId)
        => member != null && (pin == null || pin.Admits(tenantId, upn, member.ObjectId, callerObjectId));

    /// <summary>
    /// Reports that the member row of <paramref name="upn"/> in <paramref name="tenantId"/> is pinned to another
    /// account than the one acting under that UPN: at most once per tenant, UPN and day on this instance.
    /// </summary>
    internal void Report(string tenantId, string upn)
    {
        if (_cache == null || _opsEvents == null)
            return;
        try
        {
            var key = $"member-pin-mismatch:{tenantId}:{upn}";
            if (_cache.TryGetValue(key, out _))
                return;
            _cache.Set(key, true, ReportWindow);

            _logger?.LogWarning(
                "[MemberPin] Member entry {Upn} in tenant {TenantId} is pinned to a different account than the caller ({Mode})",
                upn, tenantId, Enforce ? "denied" : "shadow: still counts");
            _ = _opsEvents.Value.RecordMemberEntryBoundToOtherAccountAsync(tenantId, upn, Enforce)
                .ContinueWith(
                    t => _logger?.LogWarning(t.Exception?.InnerException, "MemberEntryBoundToOtherAccount ops event failed"),
                    TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            // Never let the observer break an authorization read.
            _logger?.LogWarning(ex, "Member pin mismatch reporting failed");
        }
    }
}
