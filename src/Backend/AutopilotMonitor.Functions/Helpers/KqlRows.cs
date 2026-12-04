using System.Globalization;
using System.Text.Json;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// What the fixed Kusto queries of the backend share: the datetime literal a query text carries and typed access to
/// the rows of a result table. A result cell is the JSON the store produced (<see cref="KqlTable"/>), so every
/// reader names the value kind it accepts and reads anything else as empty. That includes text that is no
/// well-formed text: a log holds what callers sent, and one such value must not fail the reader of a whole result.
/// </summary>
internal static class KqlRows
{
    /// <summary>A UTC instant as the literal a query text carries: <c>datetime(2026-12-04T10:00:00Z)</c>.</summary>
    internal static string Literal(DateTime utc)
        => $"datetime({utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)})";

    /// <summary>Maps every row of <paramref name="table"/>, cells addressed by column name.</summary>
    internal static List<T> Read<T>(KqlTable table, Func<KqlRow, T> map)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < table.Columns.Count; i++)
            index[table.Columns[i].Name] = i;

        var result = new List<T>(table.Rows.Count);
        foreach (var row in table.Rows)
            result.Add(map(new KqlRow(index, row)));
        return result;
    }
}

/// <summary>Typed access to one Kusto row by column name; a missing column or a null cell reads as empty.</summary>
internal readonly struct KqlRow
{
    private readonly Dictionary<string, int> _index;
    private readonly IReadOnlyList<JsonElement> _cells;

    public KqlRow(Dictionary<string, int> index, IReadOnlyList<JsonElement> cells)
    {
        _index = index;
        _cells = cells;
    }

    private JsonElement? Cell(string column)
        => _index.TryGetValue(column, out var i) && i < _cells.Count && _cells[i].ValueKind != JsonValueKind.Null
            ? _cells[i]
            : null;

    /// <summary>
    /// The text of a string cell, or null when it is no well-formed text: JSON can carry half a surrogate pair as an
    /// escape, and reading such a string throws.
    /// </summary>
    private static string? Text(JsonElement cell)
    {
        try
        {
            return cell.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public string Str(string column) => Cell(column) is { ValueKind: JsonValueKind.String } c ? Text(c) ?? string.Empty : string.Empty;

    public long Long(string column) => LongOrNull(column) ?? 0;

    public long? LongOrNull(string column) => Cell(column) switch
    {
        { ValueKind: JsonValueKind.Number } c when c.TryGetInt64(out var l) => l,
        { ValueKind: JsonValueKind.Number } c => (long)Math.Round(c.GetDouble()),
        _ => null,
    };

    public double? DoubleOrNull(string column) => Cell(column) is { ValueKind: JsonValueKind.Number } c ? c.GetDouble() : null;

    public DateTime? Date(string column)
        => Cell(column) is { ValueKind: JsonValueKind.String } c
           && DateTime.TryParse(Text(c), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : null;

    /// <summary>
    /// The text values of a dynamic array cell (<c>make_set</c>, <c>make_list</c>). The store hands such a cell over
    /// either as a JSON array or as a string that holds one; both read the same, anything else as no values.
    /// </summary>
    public IReadOnlyList<string> Strings(string column)
    {
        if (Cell(column) is not { } cell) return Array.Empty<string>();
        if (cell.ValueKind == JsonValueKind.Array) return TextItems(cell);
        if (cell.ValueKind != JsonValueKind.String) return Array.Empty<string>();
        try
        {
            using var parsed = JsonDocument.Parse(Text(cell) ?? string.Empty);
            return parsed.RootElement.ValueKind == JsonValueKind.Array ? TextItems(parsed.RootElement) : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static List<string> TextItems(JsonElement array)
    {
        var items = new List<string>();
        foreach (var item in array.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && Text(item) is { Length: > 0 } text)
                items.Add(text);
        return items;
    }
}
