// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Services;

/// <summary>What a tile shows for an <see cref="AllowedOperationMode"/>: points (clustered or not), tracks from a zoom.</summary>
public sealed record TileContent(bool ClusterPoints, bool ShowPoints, bool ShowTracks, int TrackZoom)
{
    public static TileContent From(AllowedOperationMode operationmode, bool enableclustering, int displaytracksonzoomlevel) =>
        operationmode switch
        {
            AllowedOperationMode.points => new(enableclustering, true, false, 0),
            // tracks-only: no point clusters to worry about, show from zoom 0 by default
            AllowedOperationMode.tracks => new(enableclustering, false, true, 0),
            // combined mode: use caller-supplied threshold to avoid visual clutter at low zoom
            AllowedOperationMode.pointsandtracks => new(enableclustering, true, true, displaytracksonzoomlevel),
            _ => throw new ArgumentOutOfRangeException(nameof(operationmode))
        };
}
