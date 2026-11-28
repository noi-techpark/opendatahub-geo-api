// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// One layer tile: the keys it reads and the parameters of both tile endpoints. A single-key tile is a tile of one
/// key whose features do not carry <c>key</c> and whose clusters carry no <c>counts</c>; a merged tile tags both.
/// </summary>
public sealed record TileRequest(
    IReadOnlyList<string> Keys,
    bool TagsKeys,
    int Z, int X, int Y,
    string? JsonSelector,
    AllowedOperationMode Mode,
    bool Cluster,
    int TrackZoom,
    ClusterOptions ClusterOptions,
    TileFilter? Filter)
{
    public const int MaxZoom = 24;
    public const int MaxTrackZoom = 22;
    public const int DefaultTrackZoom = 12;

    public TileContent Content => TileContent.From(Mode, Cluster, TrackZoom);

    /// <summary>Validates every parameter but the keys and parses the filter; the error is a problem detail.</summary>
    public static (TileRequest? Request, string? Error) Create(IReadOnlyList<string> keys, bool tagsKeys, int z, int x, int y,
        string? jsonselector, AllowedOperationMode mode, bool cluster, int trackZoom, int clusterRadius, int clusterMaxZoom,
        string? filter)
    {
        var clusterOptions = new ClusterOptions(clusterRadius, clusterMaxZoom);
        if (z is < 0 or > MaxZoom || x < 0 || y < 0 || x >= 1 << z || y >= 1 << z)
            return (null, $"z must be 0 to {MaxZoom} and x and y 0 to 2^z - 1.");
        if (!Enum.IsDefined(mode))
            return (null, "operationmode must be points, tracks or pointsandtracks.");
        if (trackZoom is < 0 or > MaxTrackZoom)
            return (null, $"displaytracksonzoomlevel must be 0 to {MaxTrackZoom}.");
        if (!clusterOptions.IsValid)
            return (null, $"clusterradius must be {ClusterOptions.MinRadius} to {ClusterOptions.MaxRadius} and " +
                $"clustermaxzoom {ClusterOptions.MinMaxZoom} to {ClusterOptions.MaxMaxZoom}.");
        if (!Services.JsonSelector.IsValid(jsonselector))
            return (null, "jsonselector must be comma-separated property paths of [A-Za-z0-9_] segments, " +
                "joined by . or written ['a.b'].");
        var (parsed, filterError) = TileFilter.Parse(filter);
        if (filterError != null)
            return (null, filterError);
        return (new TileRequest(keys, tagsKeys, z, x, y, jsonselector, mode, cluster, trackZoom, clusterOptions, parsed), null);
    }
}
