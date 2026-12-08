using System.Diagnostics.CodeAnalysis;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// The gate for a link the backend passes on from content it does not write itself, such as the docs feed:
/// only an absolute https URL becomes an alert button or an anchor in an e-mail.
/// </summary>
internal static class WebLink
{
    public static bool IsHttps([NotNullWhen(true)] string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
