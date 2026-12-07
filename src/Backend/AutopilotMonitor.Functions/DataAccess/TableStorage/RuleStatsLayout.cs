using System;
using System.Collections.Generic;
using System.Linq;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage
{
    /// <summary>
    /// Key layout of the <c>RuleStats</c> table (D-199): PartitionKey <c>{scope}_{yyyy-MM-dd}</c>
    /// where scope is a tenant id or <see cref="GlobalScope"/>, RowKey = ruleId. One partition
    /// per scope and day: the writer folds a whole analysis into one read plus one transaction,
    /// every reader is a PartitionKey range, and tenant offboarding wipes <c>{tenantId}_*</c>
    /// like every other composite-key table.
    /// </summary>
    internal static class RuleStatsKeys
    {
        public const string GlobalScope = "global";

        public static string PartitionKey(string scope, string date) => $"{scope}_{date}";

        public static string RowKey(string ruleId) => ruleId;

        /// <summary>Scope, date and rule id of a row: the scope is the PartitionKey up to its last underscore.</summary>
        public static (string Scope, string Date, string RuleId) Parse(string partitionKey, string rowKey)
        {
            var split = partitionKey.LastIndexOf('_');
            return split > 0
                ? (partitionKey.Substring(0, split), partitionKey.Substring(split + 1), rowKey)
                : (partitionKey, string.Empty, rowKey);
        }
    }

    /// <summary>
    /// The per-rule sum of a batch of <see cref="RuleStatIncrement"/>s: what one transaction
    /// adds to a row. Metadata comes from the last increment of the rule (title/category/
    /// severity are refreshed on every write, as before).
    /// </summary>
    internal sealed record RuleStatDelta(
        string RuleId,
        string RuleType,
        string RuleTitle,
        string Category,
        string Severity,
        int Evaluations,
        int Fires,
        long ConfidenceScoreSum)
    {
        public static List<RuleStatDelta> Merge(IEnumerable<RuleStatIncrement> increments)
        {
            var byRule = new Dictionary<string, RuleStatDelta>(StringComparer.Ordinal);
            foreach (var inc in increments)
            {
                var fires = inc.Fired ? 1 : 0;
                var confidence = inc.Fired && inc.ConfidenceScore.HasValue ? inc.ConfidenceScore.Value : 0L;
                byRule[inc.RuleId] = byRule.TryGetValue(inc.RuleId, out var existing)
                    ? existing with
                    {
                        RuleTitle = inc.RuleTitle,
                        Category = inc.Category,
                        Severity = inc.Severity,
                        Evaluations = existing.Evaluations + 1,
                        Fires = existing.Fires + fires,
                        ConfidenceScoreSum = existing.ConfidenceScoreSum + confidence,
                    }
                    : new RuleStatDelta(inc.RuleId, inc.RuleType, inc.RuleTitle, inc.Category, inc.Severity, 1, fires, confidence);
            }
            return byRule.Values.ToList();
        }
    }
}
