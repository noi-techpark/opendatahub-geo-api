// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Models;

/// <summary>
/// A type of filterable attribute. Every rule that depends on the type lives here: which values are listed and
/// accepted in a tile filter, in C# and in SQL, and which type several declarations of one name merge to. A new
/// type is one more instance in <see cref="All"/>.
/// </summary>
public sealed class LayerFilterType
{
    public static readonly LayerFilterType Bool = new("bool", ["true", "false"]);
    public static readonly LayerFilterType Enum = new("enum", null);

    public static IReadOnlyList<LayerFilterType> All { get; } = [Bool, Enum];

    /// <summary>The type of a name declared with different types by several layers: the one that accepts any value.</summary>
    public static LayerFilterType Fallback => Enum;

    /// <summary>The names as a regular expression alternation, for the declaration syntax.</summary>
    public static string NameAlternation { get; } = string.Join('|', All.Select(t => t.Name));

    public string Name { get; }

    /// <summary>The only values the type takes, or null when it takes any.</summary>
    public IReadOnlyList<string>? Values { get; }

    private LayerFilterType(string name, IReadOnlyList<string>? values)
    {
        Name = name;
        Values = values;
    }

    public static LayerFilterType? Find(string? name) => All.FirstOrDefault(t => t.Name == name);

    public static LayerFilterType Of(string name) =>
        Find(name) ?? throw new ArgumentException($"Unknown filter type {name}.", nameof(name));

    public bool Accepts(string value) => Values == null || Values.Contains(value, StringComparer.Ordinal);

    /// <summary>One type when every declaration agrees, otherwise <see cref="Fallback"/>.</summary>
    public static LayerFilterType Merge(IEnumerable<LayerFilterType> types)
    {
        var distinct = types.Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : Fallback;
    }

    /// <summary>
    /// A SQL boolean that is true when <paramref name="value"/> is a value of the type named by
    /// <paramref name="typeName"/>; both are SQL expressions. Built from <see cref="All"/>, so SQL and C# agree.
    /// </summary>
    public static string SqlAccepts(string typeName, string value) =>
        "CASE " + typeName + string.Concat(All.Select(t => $" WHEN '{t.Name}' THEN " + (t.Values == null
            ? "true"
            : $"{value} IN ({string.Join(", ", t.Values.Select(v => $"'{v}'"))})"))) + " END";

    public string ValuesDescription => Values == null ? "any value" : string.Join(" and ", Values);

    public override string ToString() => Name;
}
