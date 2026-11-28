// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Services;

/// <summary>
/// Grid clustering settings. <see cref="Radius"/> and <see cref="MaxZoom"/> mean what MapLibre's
/// <c>clusterRadius</c> (in 1/512 of a tile) and <c>clusterMaxZoom</c> mean, so the defaults reproduce the
/// density of the Open Data Hub databrowser map.
/// </summary>
public sealed record ClusterOptions(int Radius = ClusterOptions.DefaultRadius, int MaxZoom = ClusterOptions.DefaultMaxZoom)
{
    public const int DefaultRadius = 50;
    public const int MinRadius = 10;
    public const int MaxRadius = 200;
    public const int DefaultMaxZoom = 16;
    public const int MinMaxZoom = 0;
    public const int MaxMaxZoom = 24;

    // A greedy radius-R clusterer (supercluster) leaves one cluster per ~(1.7 R)^2 pixels of populated map; a
    // measurement on about 16,000 real points at z6-z12 against supercluster with radius 50.
    private const double CellToRadius = 1.7;
    private const int TilePixels = 512;

    public static ClusterOptions Default { get; } = new();

    public bool IsValid => Radius is >= MinRadius and <= MaxRadius && MaxZoom is >= MinMaxZoom and <= MaxMaxZoom;

    /// <summary>
    /// Whole number of grid cells per tile edge, so the cell edges coincide with the tile edges and
    /// neighbouring tiles cluster identically.
    /// </summary>
    public int CellsPerTile => Math.Max(1, (int)Math.Round(TilePixels / (CellToRadius * Radius)));
}
