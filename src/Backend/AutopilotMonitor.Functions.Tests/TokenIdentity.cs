using AutopilotMonitor.Functions.Security;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The identity a validated token yields (<see cref="AdminIdentity.FromPrincipal"/>): the normalized triple plus what a
/// member's token says, issued now unless a test names the time. Null when upn, tid or oid is missing, exactly like the
/// production factory.
/// </summary>
internal static class TokenIdentity
{
    public static AdminIdentity? Of(string? upn, string? tenantId, string? objectId, bool clientCapped = false,
        DateTime? issuedAtUtc = null)
        => AdminIdentity.Create(upn, tenantId, objectId, clientCapped) is { } identity
            ? identity with { Token = Member(issuedAtUtc ?? DateTime.UtcNow) }
            : null;

    /// <summary>What the token of a member of its tenant says, issued at <paramref name="issuedAtUtc"/> (null: without an <c>iat</c>).</summary>
    public static TokenFacts Member(DateTime? issuedAtUtc) => new(issuedAtUtc, ExternalSignal: null);

    /// <summary>What the token of a guest says: Entra's guest flag.</summary>
    public static TokenFacts External(DateTime? issuedAtUtc) => new(issuedAtUtc, ExternalSignal: GuestFlag);

    /// <summary>The signal <see cref="External"/> carries, as the log names it.</summary>
    public const string GuestFlag = "acct=1";
}
