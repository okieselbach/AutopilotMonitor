using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AutopilotMonitor.Functions.Services.SessionCopy
{
    /// <summary>
    /// Applies the replacements of a session copy to a string in one pass: case-insensitive, at every position the
    /// longest source value first, and a purely alphanumeric source value only as a whole word, so a short word never
    /// rewrites the middle of a longer one ("nats" stays in "formats"). One pass also means the output of one
    /// replacement is never matched again by another.
    /// </summary>
    internal sealed class SessionCopyReplacer
    {
        /// <summary>Upper bound for one regex call; literal alternatives cannot backtrack, so only a defect reaches it.</summary>
        internal static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(10);

        // A word boundary that also understands JSON-escaped text: a value right after an escaped newline, tab or
        // quote (\n, \r, \t, \u0022) is preceded by a letter in the raw string.
        private const string WordStart = @"(?:(?<![A-Za-z0-9])|(?<=\\n)|(?<=\\r)|(?<=\\t)|(?<=u0022))";
        private const string WordEnd = @"(?![A-Za-z0-9])";

        private readonly Regex? _regex;
        private readonly string[] _replacements;

        /// <param name="replacements">Source value → replacement; source values are unique ignoring case.</param>
        public SessionCopyReplacer(IEnumerable<KeyValuePair<string, string>> replacements)
        {
            var ordered = replacements
                .Where(r => !string.IsNullOrEmpty(r.Key))
                .OrderByDescending(r => r.Key.Length)
                .ThenBy(r => r.Key, StringComparer.Ordinal)
                .ToList();
            _replacements = ordered.Select(r => r.Value).ToArray();
            if (ordered.Count == 0)
                return;

            var pattern = new StringBuilder();
            foreach (var (from, _) in ordered)
            {
                if (pattern.Length > 0)
                    pattern.Append('|');
                pattern.Append('(');
                if (IsWord(from))
                    pattern.Append(WordStart).Append(Regex.Escape(from)).Append(WordEnd);
                else
                    pattern.Append(Regex.Escape(from));
                pattern.Append(')');
            }
            _regex = new Regex(pattern.ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, MatchTimeout);
        }

        public string Replace(string text)
        {
            if (_regex == null || string.IsNullOrEmpty(text))
                return text;
            return _regex.Replace(text, match =>
            {
                // Group i + 1 is alternative i; the first successful one is the one that matched.
                for (var i = 1; i < match.Groups.Count; i++)
                {
                    if (match.Groups[i].Success)
                        return _replacements[i - 1];
                }
                return match.Value;
            });
        }

        internal static bool IsWord(string value)
        {
            foreach (var c in value)
            {
                if (!(c is >= 'A' and <= 'Z' || c is >= 'a' and <= 'z' || c is >= '0' and <= '9'))
                    return false;
            }
            return value.Length > 0;
        }
    }

    /// <summary>
    /// Finds source values in the copy: a plain case-insensitive substring search, stricter than the replacer on
    /// purpose. A source value glued into a longer word ("NATSImage.png") is left by the replacer and found here; the
    /// caller then decides with an explicit replacement.
    /// </summary>
    internal sealed class SessionCopyLeakScanner
    {
        private readonly Regex? _regex;

        public SessionCopyLeakScanner(IEnumerable<string> needles)
        {
            var ordered = needles
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(n => n.Length)
                .ThenBy(n => n, StringComparer.Ordinal)
                .ToList();
            if (ordered.Count == 0)
                return;
            _regex = new Regex(string.Join("|", ordered.Select(Regex.Escape)),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                SessionCopyReplacer.MatchTimeout);
        }

        /// <summary>Every source value in <paramref name="text"/>, leftmost first.</summary>
        public IEnumerable<Match> Find(string? text)
        {
            if (_regex == null || string.IsNullOrEmpty(text))
                yield break;
            for (var match = _regex.Match(text); match.Success; match = match.NextMatch())
                yield return match;
        }

        /// <summary>The text around a hit, on one line.</summary>
        public static string Context(string text, Match match, int radius = 40)
        {
            var start = Math.Max(0, match.Index - radius);
            var end = Math.Min(text.Length, match.Index + match.Length + radius);
            return text.Substring(start, end - start).Replace('\r', ' ').Replace('\n', ' ');
        }
    }
}
