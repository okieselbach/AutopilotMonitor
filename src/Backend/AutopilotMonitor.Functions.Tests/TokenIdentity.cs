using AutopilotMonitor.Functions.Security;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The identity a validated token yields (<see cref="AdminIdentity.FromPrincipal"/>): the normalized triple plus the
/// token's <c>iat</c>, now unless a test names it. Null when upn, tid or oid is missing, exactly like the production
/// factory.
/// </summary>
internal static class TokenIdentity
{
    public static AdminIdentity? Of(string? upn, string? tenantId, string? objectId, bool clientCapped = false,
        DateTime? issuedAtUtc = null)
        => AdminIdentity.Create(upn, tenantId, objectId, clientCapped) is { } identity
            ? identity with { IssuedAtUtc = issuedAtUtc ?? DateTime.UtcNow }
            : null;
}
