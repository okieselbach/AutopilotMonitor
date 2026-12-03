namespace AutopilotMonitor.Functions.Security;

/// <summary>
/// Whether a token was issued after a row was last written (D-462). An unpinned identity binding is pinned, and the roles
/// behind it count, only for a token Entra issued after the binding's last write (a grant, a rebind, a restore): a token
/// from before that write may belong to whoever held the UPN then, and it gets nothing from the binding.
/// <para>
/// Entra dates <c>iat</c> back by five minutes (measured 2026-12-03: now − iat was 300 s on every fresh token), so a token
/// fetched right after the write would read as five minutes older than the write. One minute covers the difference
/// between the clocks of Entra and the storage service.
/// </para>
/// </summary>
public static class TokenFreshness
{
    /// <summary>How far Entra dates <c>iat</c> back before the actual issue.</summary>
    internal static readonly TimeSpan EntraBackdating = TimeSpan.FromMinutes(5);

    /// <summary>Tolerance between the clocks of Entra and the storage service.</summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(1);

    /// <summary>
    /// True when the token with <paramref name="issuedAtUtc"/> (its <c>iat</c>, UTC) was issued after
    /// <paramref name="writtenAt"/>; false when either is unknown (an identity without a token, a row without a timestamp).
    /// </summary>
    public static bool IssuedAfter(DateTime? issuedAtUtc, DateTimeOffset? writtenAt)
        => issuedAtUtc is { } issued && writtenAt is { } written
           && issued + EntraBackdating >= written.UtcDateTime - ClockTolerance;
}
