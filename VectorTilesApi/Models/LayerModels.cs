// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.RegularExpressions;

namespace OpenDataHubVectorTileApi.Models;

public record LayerIngestRequest(string Source, string Version);

public record LayerStatus(string Key, string Version, string Status, long FeatureCount,
    double[]? Bounds, string[] Layers, string? Error);

public static partial class LayerKey
{
    [GeneratedRegex(@"\A[a-z0-9.-]+\z")]
    private static partial Regex KeyRegex();

    public static bool IsValid(string? key) => key != null && KeyRegex().IsMatch(key);
}
