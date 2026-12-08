using System.Reflection;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Reflection checks for the Store → Map projections of the table repositories: every public property
/// of a model lands in the entity and comes back unchanged, dates are stored as UTC without moving, and
/// the fixture is strong enough to catch a dropped or swapped column. A property added to a model is
/// covered without touching the tests that use these.
/// </summary>
internal static class TableMappingAssert
{
    internal static PropertyInfo[] PublicProperties<T>()
        => typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);

    internal static IEnumerable<PropertyInfo> DateProperties<T>()
        => PublicProperties<T>().Where(p => p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?));

    /// <summary>Every public property of <paramref name="expected"/> equals the one on <paramref name="actual"/>, except the named ones.</summary>
    internal static void AssertSameProperties<T>(T expected, T actual, params string[] except) where T : class
    {
        var mismatches = PublicProperties<T>()
            .Where(p => !except.Contains(p.Name))
            .Where(p => !Equals(p.GetValue(expected), p.GetValue(actual)))
            .Select(p => $"{typeof(T).Name}.{p.Name}: expected '{p.GetValue(expected)}', got '{p.GetValue(actual)}'")
            .ToList();
        Assert.Empty(mismatches);
    }

    /// <summary>
    /// The round trip is only as strong as its input: a property left at its default would survive a
    /// dropped column unnoticed, and two properties sharing a value would hide swapped columns. Properties
    /// named in <paramref name="sharingValues"/> may share a value (two flags cannot both be distinct and
    /// non-default); the caller covers their swap with a second fixture.
    /// </summary>
    internal static void AssertFixtureIsDistinctAndNonDefault<T>(T fixture, params string[] sharingValues) where T : class, new()
    {
        var blank = new T();
        var atDefault = PublicProperties<T>()
            .Where(p => Equals(p.GetValue(fixture), p.GetValue(blank)))
            .Select(p => p.Name)
            .ToList();
        Assert.Empty(atDefault);

        var duplicates = PublicProperties<T>()
            .Where(p => !sharingValues.Contains(p.Name))
            .Select(p => p.GetValue(fixture))
            .OfType<object>()
            .GroupBy(v => v)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}")
            .ToList();
        Assert.Empty(duplicates);
    }

    /// <summary>
    /// Every public property of <typeparamref name="T"/> lands in the entity: as the column of the same
    /// name, or under its documented key mapping. A property added to the model without a Store line fails here.
    /// </summary>
    internal static void AssertEveryPropertyIsStored<T>(TableEntity entity, IReadOnlyDictionary<string, string> keyMappings, params string[] notStored)
    {
        var missing = PublicProperties<T>()
            .Where(p => !notStored.Contains(p.Name))
            .Select(p => keyMappings.GetValueOrDefault(p.Name) ?? p.Name)
            .Where(column => !entity.ContainsKey(column))
            .ToList();
        Assert.Empty(missing);
    }

    /// <summary>Relabels every date of the model as Unspecified without moving it — a value parsed from JSON without a zone designator.</summary>
    internal static T WithUnspecifiedKinds<T>(T model) where T : class
    {
        foreach (var p in DateProperties<T>())
        {
            if (p.GetValue(model) is DateTime dt)
                p.SetValue(model, DateTime.SpecifyKind(dt, DateTimeKind.Unspecified));
        }
        return model;
    }

    /// <summary>
    /// Store labels every date Utc (Edm.DateTime is UTC-only; an Unspecified or Local value would be
    /// serialised with a shift or without a zone): every DateTime column of the entity and every date
    /// of the mapped model carries Kind Utc with the input's ticks untouched.
    /// </summary>
    internal static void AssertDatesStoredAsUtc<T>(T input, TableEntity entity, T mapped) where T : class
    {
        var nonUtcColumns = entity.Keys
            .Where(key => entity[key] is DateTime dt && dt.Kind != DateTimeKind.Utc)
            .ToList();
        Assert.Empty(nonUtcColumns);

        var mismatches = new List<string>();
        foreach (var p in DateProperties<T>())
        {
            if (p.GetValue(input) is not DateTime expected)
                continue;
            if (p.GetValue(mapped) is not DateTime actual || actual.Kind != DateTimeKind.Utc || actual.Ticks != expected.Ticks)
                mismatches.Add($"{p.Name}: expected ticks {expected.Ticks} as Utc, got '{p.GetValue(mapped)}'");
        }
        Assert.Empty(mismatches);
    }
}
