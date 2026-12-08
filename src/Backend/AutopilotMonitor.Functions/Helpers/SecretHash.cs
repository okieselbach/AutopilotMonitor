using System.Security.Cryptography;
using System.Text;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// The stored form of a random secret that travels as text in a link, a code or a header (push
/// pairing code, e-mail updates confirmation code and unsubscribe token): base64url(SHA-256) of its
/// ASCII bytes. Rows keyed by it are found with a point read, and reading the table yields no usable
/// secret. Callers check the secret's shape first, so the ASCII mapping never folds characters.
/// </summary>
internal static class SecretHash
{
    public static string Of(string secret)
        => System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));
}
