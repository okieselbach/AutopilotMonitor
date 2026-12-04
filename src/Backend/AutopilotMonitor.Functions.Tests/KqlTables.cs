using System.Text.Json;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Builds the result table of a Kusto query for a parser test: cells are the JSON the store would send. A cell
/// given as a <see cref="JsonElement"/> is taken as it is, for JSON no .NET value serializes to.
/// </summary>
internal static class KqlTables
{
    internal static KqlTable Of(string[] columns, params object?[][] rows)
        => new()
        {
            Name = "PrimaryResult",
            Columns = columns.Select(c => new KqlColumn { Name = c, Type = "dynamic" }).ToList(),
            Rows = rows.Select(r => (IReadOnlyList<JsonElement>)r.Select(cell => cell is JsonElement json ? json : JsonSerializer.SerializeToElement(cell)).ToList()).ToList(),
        };
}
