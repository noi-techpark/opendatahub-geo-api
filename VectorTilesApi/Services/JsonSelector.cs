// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.RegularExpressions;

namespace OpenDataHubVectorTileApi.Services;

/// <summary>
/// The <c>jsonselector</c> parameter shared by every tile path: a comma-separated list of property paths, each
/// written into the tile's <c>data</c> under its dotted name.
/// </summary>
public static partial class JsonSelector
{
    [GeneratedRegex(@"\A[A-Za-z0-9_]+(\.[A-Za-z0-9_]+|\['[A-Za-z0-9_.]+'\])*\z")]
    private static partial Regex StrictPathRegex();

    // Only alphanumeric, underscores, and dots (for bracket-notation keys) are allowed in a segment, so no
    // single quote can break out of the SQL literal.
    [GeneratedRegex(@"^[A-Za-z0-9_.]+$")]
    private static partial Regex SafeSegmentRegex();

    /// <summary>True for an absent selector or one whose every path has the strict syntax the layer tiles accept.</summary>
    public static bool IsValid(string? selector) => selector == null ||
        selector.Split(',').All(path => StrictPathRegex().IsMatch(path.Trim()));

    /// <summary>
    /// The select expression of a feature's <c>data</c> over the jsonb column <c>data</c>, and the aggregate that
    /// picks it for a cell of one point.
    /// </summary>
    /// <exception cref="ArgumentException">A segment holds a character that is not allowed.</exception>
    public static (string Select, string ClusterSelect) Build(string selector)
    {
        var jsonBuildParts = selector.Split(',').Select(p =>
        {
            var trimmed = p.Trim();
            var cleanName = string.Join(".", SplitPath(trimmed)); // "Mapping.tirol.mapservices.eu.id"
            return $"'{cleanName}', {ToPostgresJsonPath(trimmed)}"; // data->'Mapping'->'tirol.mapservices.eu'->'id'
        });
        return ($"jsonb_strip_nulls(jsonb_build_object({string.Join(", ", jsonBuildParts)})) AS data", "jsonb_agg(data)->0");
    }

    /// <summary>
    /// Splits a field path respecting bracket notation for keys containing dots.
    /// e.g. "Mapping['tirol.mapservices.eu'].id" or "Mapping.tirol.mapservices.eu.id"
    /// </summary>
    private static IEnumerable<string> SplitPath(string field) =>
        Regex.Matches(field, @"\['([^']+)'\]|([^.\[]+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);

    private static string ToPostgresJsonPath(string field) => SplitPath(field).Aggregate("data", (path, segment) =>
        SafeSegmentRegex().IsMatch(segment)
            ? $"{path}->'{segment}'"
            : throw new ArgumentException($"Invalid jsonselector segment: '{segment}'"));
}
