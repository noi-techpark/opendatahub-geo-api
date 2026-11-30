// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// The distance, in EPSG:4326 degrees, under which a layer tile merges vertices of a line or an area.
/// </summary>
/// <remarks>
/// It is a few grid units of the MVT extent, so it follows the zoom: a client draws a tile on 512 pixels, so half a
/// pixel is <see cref="GridUnits"/> units of the 4096 grid, and anything finer is lost to the grid or the screen anyway.
/// A degree of latitude is as long as a degree of longitude only at the equator; the tolerance is scaled by the cosine
/// of the tile's centre latitude so it stays about half a pixel in both directions instead of twice that at 60°.
/// </remarks>
public static class TileSimplification
{
    public const double GridUnits = 4;
    public const int Extent = 4096;

    /// <summary>About 0.2 m, below the precision of any source and of the grid at zoom 22.</summary>
    public const double MinimumDegrees = 2e-6;

    public static double Tolerance(int z, int y)
    {
        var tiles = Math.Pow(2, z);
        var centreLatitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * (y + 0.5) / tiles)));
        var gridUnitDegrees = 360 / tiles / Extent;
        return Math.Max(MinimumDegrees, GridUnits * gridUnitDegrees * Math.Cos(centreLatitude));
    }
}
