using System.Globalization;
using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// The one check a typed UPN passes before it becomes a role row (D-461). Outer whitespace is trimmed (a paste from mail
/// or chat) and the name lowercased; a value that cannot be anyone's sign-in name is refused with a plain reason instead
/// of being stored, bound and audited under a key nobody signs in with. Removal, revoke and update routes take the
/// stored key as it is, so a row stored before this check stays removable.
/// </summary>
internal static class UpnInput
{
    internal const int MaxLength = 256;

    internal const string Required = "UPN is required";

    /// <summary>
    /// Checks <paramref name="raw"/> and hands back the form it is stored under (trimmed, lowercase) in
    /// <paramref name="upn"/>. Returns the 400 text, or null when the value is a UPN.
    /// </summary>
    internal static string? Normalize(string? raw, out string upn)
    {
        upn = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (upn.Length == 0)
            return Required;
        if (upn.Length > MaxLength)
            return $"The UPN is longer than {MaxLength} characters.";

        foreach (var c in upn)
        {
            if (char.IsWhiteSpace(c))
                return "The UPN contains a space. Check for a stray character, for example after the domain.";
            // Format characters (zero-width space, byte order mark, direction marks) are invisible and are not
            // whitespace to char.IsWhiteSpace.
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return "The UPN contains an invisible character, most likely from copy and paste. Type it again.";
            if (TableKeySanitizer.IsRejectedInKeys(c))
                return "The UPN cannot contain / \\ # or ?. For a guest account (#EXT#), enter the UPN the person signs in with in their home tenant.";
        }

        if (Constants.PrincipalKeys.IsApplication(upn))
            return $"The prefix {Constants.PrincipalKeys.ApplicationPrefix} is reserved for service principals. Enter a person's UPN.";

        var at = upn.IndexOf('@');
        if (at <= 0 || at != upn.LastIndexOf('@') || !IsDomain(upn[(at + 1)..]))
            return "Enter the UPN as name@domain, for example jane@contoso.com.";
        return null;
    }

    /// <summary>
    /// <see cref="Normalize"/> for a field that also takes a service principal's member key, <c>app:</c> followed by
    /// its application (client) id; that key comes back in its stored form.
    /// </summary>
    internal static string? NormalizePrincipalKey(string? raw, out string key)
    {
        var applicationId = Constants.PrincipalKeys.TryGetApplicationId(raw?.Trim());
        if (applicationId == null)
            return Normalize(raw, out key);

        key = Constants.PrincipalKeys.ForApplication(applicationId);
        return Guid.TryParse(applicationId, out _)
            ? null
            : $"A service principal is {Constants.PrincipalKeys.ApplicationPrefix} followed by its application (client) id.";
    }

    /// <summary>At least two labels, none empty: refuses <c>b</c>, <c>.b.com</c>, <c>b..com</c> and <c>b.com.</c>.</summary>
    private static bool IsDomain(string domain)
        => domain.Contains('.') && domain.Split('.').All(label => label.Length > 0);
}
