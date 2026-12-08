using System.Security.Cryptography;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;

namespace AutopilotMonitor.Functions.Services.EmailUpdates;

/// <summary>
/// The rules of a subscription row that the portal routes and the maintenance sweep share: when a row
/// still counts as a subscription, the confirmation-mail window, and the shape of the link secrets.
/// </summary>
internal static class EmailUpdateRules
{
    /// <summary>Random bytes of a confirmation code or unsubscribe token (128 bits; 22 base64url characters).</summary>
    private const int SecretBytes = 16;
    private const int SecretLength = 22;

    /// <summary>Confirmed, or pending with a link that still works. Everything else reads as "none".</summary>
    public static bool IsLive(EmailUpdateSubscription row, DateTime nowUtc)
        => row.Status == Constants.EmailUpdates.Status.Confirmed
           || (row.Status == Constants.EmailUpdates.Status.Pending && row.ConfirmExpiresUtc > nowUtc);

    /// <summary>
    /// The confirmation-mail window as of <paramref name="nowUtc"/>: the stored start and count while that
    /// window is open, else an empty one that would start now.
    /// </summary>
    public static (DateTime StartUtc, int Count) Window(EmailUpdateSubscription? row, DateTime nowUtc)
        => row is { ConfirmMailsInWindow: > 0, ConfirmWindowStartUtc: { } start }
           && start > nowUtc.AddHours(-Constants.EmailUpdates.ConfirmationWindowHours)
            ? (start, row.ConfirmMailsInWindow)
            : (nowUtc, 0);

    public static string NewSecret()
        => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SecretBytes));

    /// <summary>True for a string shaped like a secret this feature issues; anything else is refused before any lookup.</summary>
    public static bool IsPlausibleSecret(string? value)
        => value is { Length: SecretLength } && value.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
}
