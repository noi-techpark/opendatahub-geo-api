// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;

namespace OpenDataHubVectorTileApi.Models;

/// <summary>
/// A type of filterable attribute. Every rule that depends on the type lives here: which values are listed and
/// accepted in a tile filter, in C# and in SQL, what a feature's property must hold, and which type several
/// declarations of one name merge to. A new type is one more instance in <see cref="All"/>.
/// </summary>
public sealed class LayerFilterType
{
    public static readonly LayerFilterType Bool = new("bool", ["true", "false"], false);
    public static readonly LayerFilterType Enum = new("enum", null, false);

    /// <summary>A JSON array of strings; a filter value matches a feature whose array holds it.</summary>
    public static readonly LayerFilterType Set = new("set", null, true);

    public static IReadOnlyList<LayerFilterType> All { get; } = [Bool, Enum, Set];

    /// <summary>The type of a name declared as different scalar types by several layers: the one that accepts any value.</summary>
    public static LayerFilterType Fallback => Enum;

    /// <summary>The names as a regular expression alternation, for the declaration syntax.</summary>
    public static string NameAlternation { get; } = string.Join('|', All.Select(t => t.Name));

    public string Name { get; }

    /// <summary>The only values the type takes, or null when it takes any.</summary>
    public IReadOnlyList<string>? Values { get; }

    /// <summary>Whether a feature's property holds a list of values rather than one.</summary>
    public bool IsSet { get; }

    private LayerFilterType(string name, IReadOnlyList<string>? values, bool isSet)
    {
        Name = name;
        Values = values;
        IsSet = isSet;
    }

    public static LayerFilterType? Find(string? name) => All.FirstOrDefault(t => t.Name == name);

    public static LayerFilterType Of(string name) =>
        Find(name) ?? throw new ArgumentException($"Unknown filter type {name}.", nameof(name));

    public bool Accepts(string value) => Values == null || Values.Contains(value, StringComparer.Ordinal);

    /// <summary>
    /// One type when every declaration agrees, <see cref="Fallback"/> for different scalar types, and null when a set
    /// meets a scalar type: a value then means membership for some features and equality for others.
    /// </summary>
    public static LayerFilterType? Merge(IEnumerable<LayerFilterType> types)
    {
        var distinct = types.Distinct().ToList();
        if (distinct.Count == 1)
            return distinct[0];
        return distinct.Any(t => t.IsSet) ? null : Fallback;
    }

    /// <summary>Why <paramref name="value"/>, a feature's property, does not fit the type; null when it does.</summary>
    public string? Check(JsonElement value, LayerFilterLimits limits)
    {
        if (!IsSet || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Array)
            return "is not an array of strings";
        if (value.GetArrayLength() > limits.MaxSetElements)
            return $"has {value.GetArrayLength()} elements, at most {limits.MaxSetElements}";
        // Each element counts once per feature, so a repeated one would be counted twice.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
                return "is not an array of strings";
            var text = element.GetString()!;
            if (text.Length > limits.MaxSetElementLength)
                return $"has an element longer than {limits.MaxSetElementLength} characters";
            if (!seen.Add(text))
                return $"holds the element \"{text}\" twice";
        }
        return null;
    }

    /// <summary>
    /// A SQL boolean that is true when <paramref name="value"/> is a value of the type named by
    /// <paramref name="typeName"/>; both are SQL expressions. Built from <see cref="All"/>, so SQL and C# agree.
    /// </summary>
    public static string SqlAccepts(string typeName, string value) =>
        "CASE " + typeName + string.Concat(All.Select(t => $" WHEN '{t.Name}' THEN " + (t.Values == null
            ? "true"
            : $"{value} IN ({string.Join(", ", t.Values.Select(v => $"'{v}'"))})"))) + " END";

    /// <summary>
    /// A set-returning SQL expression of the values a feature counts under the type named by
    /// <paramref name="typeName"/>: every element of a set, the one value of any other type (null when absent or
    /// JSON null). <paramref name="property"/> is the property as <c>jsonb</c>.
    /// </summary>
    public static string SqlValues(string typeName, string property) =>
        $"jsonb_array_elements_text(CASE WHEN {typeName} IN ({string.Join(", ", All.Where(t => t.IsSet).Select(t => $"'{t.Name}'"))}) " +
        $"THEN CASE WHEN jsonb_typeof({property}) = 'array' THEN {property} END ELSE jsonb_build_array({property}) END)";

    /// <summary>
    /// A SQL boolean that is true when the property <paramref name="name"/> of <paramref name="props"/> (jsonb) holds
    /// one of <paramref name="values"/> (text[]): equals one, or for a set has one as an element.
    /// </summary>
    /// <remarks>
    /// <c>?|</c> also matches a JSON string equal to a value, so a set relies on <see cref="Check"/> having refused
    /// every feature whose property is not an array of strings.
    /// </remarks>
    public string SqlMatches(string props, string name, string values) =>
        IsSet ? $"(({props} -> {name}) ?| {values})" : $"(({props} ->> {name}) = ANY({values}))";

    public string ValuesDescription => Values == null ? "any value" : string.Join(" and ", Values);

    public override string ToString() => Name;
}

/// <summary>What a feature's property may hold for a <see cref="LayerFilterType.Set"/> attribute.</summary>
public sealed record LayerFilterLimits(int MaxSetElements, int MaxSetElementLength)
{
    public static LayerFilterLimits Default { get; } = new(64, 256);
}
