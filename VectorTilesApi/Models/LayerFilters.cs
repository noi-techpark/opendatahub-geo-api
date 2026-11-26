// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text;
using System.Text.RegularExpressions;

namespace OpenDataHubVectorTileApi.Models;

/// <summary>
/// A filterable attribute of a layer version: its name, <c>bool</c> or <c>enum</c>, and the MVT layers whose features
/// carry it. <see cref="Layers"/> is null in a declaration that names no layer, which means every layer of the version.
/// </summary>
public sealed record LayerFilterDeclaration(string Name, string Type, string[]? Layers);

public sealed record LayerFilterValue(string Value, long Count);

/// <summary>The values of one filterable attribute and how many features carry each; <c>other</c> counts the rest.</summary>
public sealed record LayerFilterSummary(string Name, string Type, IReadOnlyList<LayerFilterValue> Values, long Other);

public sealed record LayerFilters(IReadOnlyList<LayerFilterSummary> Filters);

/// <summary>A tile filter names an attribute that no layer of the request declares.</summary>
public sealed class LayerFilterException(string message) : Exception(message);

public static partial class LayerFilterDeclarations
{
    public const string Bool = "bool";
    public const string Enum = "enum";
    public const int MaxEntries = 32;
    public const int MaxNames = 16;

    public const int MaxLength = 4096;

    /// <summary>Values listed per attribute; the features of every further value add up in <c>other</c>.</summary>
    public const int MaxValues = 200;

    /// <summary>Longest value listed, in characters; the features of a longer one add up in <c>other</c>.</summary>
    public const int MaxValueLength = 256;

    [GeneratedRegex(@"\A(?<name>[A-Za-z0-9_]{1,64}):(?<type>bool|enum)(:(?<layer>[A-Za-z0-9_-]{1,64}))?\z")]
    private static partial Regex EntryRegex();

    public const string Pattern = "^[A-Za-z0-9_]{1,64}:(bool|enum)(:[A-Za-z0-9_-]{1,64})?(,[A-Za-z0-9_]{1,64}:(bool|enum)(:[A-Za-z0-9_-]{1,64})?)*$";

    /// <summary>
    /// Parses <c>name:type[:layer],…</c>. Entries of one name merge their layers; an entry without a layer covers
    /// every layer. Returns null with the reason when the list is malformed or gives one name two types.
    /// </summary>
    public static (List<LayerFilterDeclaration>? Declarations, string? Error) Parse(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return ([], null);
        if (value.Length > MaxLength)
            return (null, $"filters is longer than {MaxLength} characters.");
        var entries = value.Split(',');
        if (entries.Length > MaxEntries)
            return (null, $"filters lists at most {MaxEntries} entries.");
        var byName = new Dictionary<string, (string Type, HashSet<string>? Layers)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var match = EntryRegex().Match(entry);
            if (!match.Success)
                return (null, $"filters entry '{entry}' is not name:bool|enum[:layer].");
            var name = match.Groups["name"].Value;
            if (name == "layer")
                return (null, "filters cannot declare layer: it names a feature's MVT layer and is not stored as a property.");
            var type = match.Groups["type"].Value;
            var layer = match.Groups["layer"].Success ? match.Groups["layer"].Value : null;
            if (!byName.TryGetValue(name, out var current))
                current = (type, []);
            else if (current.Type != type)
                return (null, $"filters declares {name} both as {current.Type} and as {type}.");
            if (current.Layers != null)
            {
                if (layer == null)
                    current.Layers = null;
                else
                    current.Layers.Add(layer);
            }
            byName[name] = current;
        }
        if (byName.Count > MaxNames)
            return (null, $"filters declares at most {MaxNames} attributes.");
        return (byName.OrderBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => new LayerFilterDeclaration(d.Key, d.Value.Type, d.Value.Layers?.Order(StringComparer.Ordinal).ToArray()))
            .ToList(), null);
    }

    /// <summary>
    /// Keeps the most frequent values, ties by value, and folds the rest into <c>other</c>. A <c>bool</c> lists only
    /// <c>true</c> and <c>false</c>.
    /// </summary>
    public static LayerFilterSummary Summarize(string name, string type, IEnumerable<LayerFilterValue> counts)
    {
        var ordered = counts.GroupBy(c => c.Value, StringComparer.Ordinal)
            .Select(g => new LayerFilterValue(g.Key, g.Sum(c => c.Count)))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Value, StringComparer.Ordinal).ToList();
        var listed = ordered.Where(c => type != Bool || c.Value is "true" or "false").Take(MaxValues).ToList();
        return new LayerFilterSummary(name, type, listed, ordered.Sum(c => c.Count) - listed.Sum(c => c.Count));
    }
}

public sealed record TileFilterClause(string Name, string[] Values);

/// <summary>
/// The <c>filter</c> parameter of a tile: <c>name:value|value;name:value</c>. A feature passes a clause when its
/// attribute equals one of the values; it must pass every clause. <c>\</c> escapes <c>\ | ; :</c> inside a value.
/// </summary>
public sealed partial class TileFilter
{
    public const int MaxLength = 4096;
    public const int MaxClauses = LayerFilterDeclarations.MaxNames;
    public const int MaxClauseValues = 100;

    [GeneratedRegex(@"\A[A-Za-z0-9_]{1,64}\z")]
    private static partial Regex NameRegex();

    public IReadOnlyList<TileFilterClause> Clauses { get; }

    private TileFilter(IReadOnlyList<TileFilterClause> clauses) => Clauses = clauses;

    /// <summary>Clauses sorted by name with sorted, distinct values, written back with escapes; equal filters give equal text.</summary>
    public string Canonical => string.Join(';', Clauses.Select(c => c.Name + ":" + string.Join('|', c.Values.Select(Escape))));

    public static string Escape(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '|' or ';' or ':')
                escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    /// <summary>Null filter for an absent or empty parameter; an error for a malformed one.</summary>
    public static (TileFilter? Filter, string? Error) Parse(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return (null, null);
        if (value.Length > MaxLength)
            return (null, $"filter is longer than {MaxLength} characters.");
        if (value.Any(char.IsControl))
            return (null, "filter contains a control character.");
        var clauses = new List<TileFilterClause>();
        var split = Split(value, ';', out var error);
        if (error != null)
            return (null, error);
        foreach (var clause in split)
        {
            var parts = Split(clause, ':', out error);
            if (error != null)
                return (null, error);
            if (parts.Count != 2 || !NameRegex().IsMatch(parts[0]))
                return (null, $"filter clause '{clause}' is not name:value|value with an attribute name of [A-Za-z0-9_]; escape : in values as \\:.");
            if (clauses.Any(c => c.Name == parts[0]))
                return (null, $"filter names {parts[0]} twice; list its values in one clause separated by |.");
            var rawValues = Split(parts[1], '|', out error);
            if (error != null)
                return (null, error);
            var values = rawValues.Select(Unescape).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (values.Length > MaxClauseValues)
                return (null, $"filter lists more than {MaxClauseValues} values for {parts[0]}.");
            clauses.Add(new TileFilterClause(parts[0], values));
        }
        if (clauses.Count > MaxClauses)
            return (null, $"filter has more than {MaxClauses} clauses.");
        return (new TileFilter(clauses.OrderBy(c => c.Name, StringComparer.Ordinal).ToList()), null);
    }

    // Splits on unescaped separators and keeps escapes for the next level; an escape of anything but \ | ; : or a
    // trailing backslash is an error.
    private static List<string> Split(string value, char separator, out string? error)
    {
        error = null;
        var parts = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\')
            {
                if (i + 1 >= value.Length || value[i + 1] is not ('\\' or '|' or ';' or ':'))
                {
                    error = "filter has a \\ that escapes nothing; only \\\\, \\|, \\; and \\: are escapes.";
                    return parts;
                }
                current.Append(c).Append(value[++i]);
            }
            else if (c == separator)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static string Unescape(string value)
    {
        var plain = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
            plain.Append(value[i] == '\\' ? value[++i] : value[i]);
        return plain.ToString();
    }
}
