using System;

namespace AutopilotMonitor.Shared.Security
{
    /// <summary>
    /// The platform HMAC key from the <c>PaginationTokenSigningKey</c> environment variable: base64 that
    /// decodes to at least <see cref="MinimumBytes"/> bytes. Continuation tokens, the download and
    /// invitation tickets and the push Topic all sign with it; each keeps its own purpose tag, so no
    /// token opens as another.
    /// </summary>
    public static class PlatformSigningKey
    {
        /// <summary>The app setting that holds the key.</summary>
        public const string EnvironmentVariable = "PaginationTokenSigningKey";

        /// <summary>
        /// Shortest accepted key in bytes. 256 bits keep HMAC-SHA256 at full strength, against quantum
        /// key search too; the MCP server's <c>OAuthStateSigningKey</c> has the same floor.
        /// </summary>
        public const int MinimumBytes = 32;

        /// <summary>
        /// The decoded key. Throws <see cref="InvalidOperationException"/> when the setting is missing,
        /// is not base64 or decodes to fewer than <see cref="MinimumBytes"/> bytes.
        /// </summary>
        /// <param name="consumer">What signs with the key, named in the error message.</param>
        public static byte[] Read(string consumer) =>
            Parse(Environment.GetEnvironmentVariable(EnvironmentVariable), consumer);

        /// <summary>
        /// The decoded key for a use that can do without it: null when the setting is missing or
        /// unusable, with the reason in <paramref name="problem"/> for the caller to log.
        /// </summary>
        /// <param name="consumer">What signs with the key, named in <paramref name="problem"/>.</param>
        /// <param name="problem">Why there is no key; never contains the key.</param>
        public static byte[]? TryRead(string consumer, out string? problem) =>
            TryParse(Environment.GetEnvironmentVariable(EnvironmentVariable), consumer, out problem);

        internal static byte[] Parse(string? raw, string consumer)
        {
            if (string.IsNullOrEmpty(raw))
                throw new InvalidOperationException(
                    $"{EnvironmentVariable} environment variable is required for {consumer} HMAC signing. " +
                    $"Set it to a base64-encoded random {MinimumBytes}-byte key.");

            byte[] key;
            try
            {
                key = Convert.FromBase64String(raw);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"{EnvironmentVariable} is not valid base64.", ex);
            }

            if (key.Length < MinimumBytes)
                throw new InvalidOperationException(
                    $"{EnvironmentVariable} decodes to {key.Length} bytes; {consumer} HMAC signing needs at least {MinimumBytes}. " +
                    $"Set it to a base64-encoded random {MinimumBytes}-byte key.");

            return key;
        }

        internal static byte[]? TryParse(string? raw, string consumer, out string? problem)
        {
            try
            {
                problem = null;
                return Parse(raw, consumer);
            }
            catch (InvalidOperationException ex)
            {
                problem = ex.Message;
                return null;
            }
        }
    }
}
