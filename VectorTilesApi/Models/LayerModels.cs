// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.RegularExpressions;

namespace OpenDataHubVectorTileApi.Models;

public record LayerStatus(string Key, string Version, string Status, long FeatureCount,
    double[]? Bounds, string[] Layers, string? Error);

public static partial class LayerKey
{
    [GeneratedRegex(@"\A[a-z0-9.-]{1,128}\z")]
    private static partial Regex KeyRegex();

    public const int MaxLength = 128;

    public const int MaxListLength = 100;

    /// <summary>Longest `counts` property a merged cluster can carry: every key, its quotes, colon and a 19-digit count, comma-separated, in braces.</summary>
    public const int MaxCountsLength = MaxListLength * (MaxLength + 2 + 1 + 19) + (MaxListLength - 1) + 2;

    public const string ListPattern = "^[a-z0-9.-]{1,128}(,[a-z0-9.-]{1,128})*$";

    public static bool IsValid(string? key) => key != null && KeyRegex().IsMatch(key);

    /// <summary>Parses a comma-separated key list of at most <see cref="MaxListLength"/> keys; duplicates collapse.</summary>
    public static string[]? ParseList(string? keys)
    {
        if (string.IsNullOrEmpty(keys))
            return null;
        var parsed = keys.Split(',');
        if (parsed.Length > MaxListLength || !parsed.All(IsValid))
            return null;
        return parsed.Distinct().ToArray();
    }
}
