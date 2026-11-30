// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

public class TileSimplificationTests
{
    [Fact]
    public void ToleranceHalvesWithEachZoomUntilTheFloor()
    {
        var previous = TileSimplification.Tolerance(8, 1 << 7);
        for (var z = 9; z <= 14; z++)
        {
            var tolerance = TileSimplification.Tolerance(z, 1 << (z - 1));
            Assert.InRange(tolerance / previous, 0.49, 0.51);
            previous = tolerance;
        }
    }

    [Fact]
    public void ToleranceIsFourGridUnitsAtTheEquator()
    {
        var tileDegrees = 360.0 / (1 << 12);
        Assert.Equal(TileSimplification.GridUnits * tileDegrees / TileSimplification.Extent,
            TileSimplification.Tolerance(12, 1 << 11), 7);
    }

    [Fact]
    public void ToleranceShrinksWithLatitudeBecauseADegreeOfLongitudeIsShorterThere()
    {
        Assert.True(TileSimplification.Tolerance(6, 22) < TileSimplification.Tolerance(6, 32) * 0.75);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(24)]
    public void ToleranceNeverDropsBelowTheFloor(int z)
    {
        Assert.Equal(TileSimplification.MinimumDegrees, TileSimplification.Tolerance(z, 1 << (z - 1)));
    }

    [Fact]
    public void ToleranceStaysFiniteAtTheEdgesOfTheWorld()
    {
        Assert.InRange(TileSimplification.Tolerance(10, 0), TileSimplification.MinimumDegrees, 1);
        Assert.InRange(TileSimplification.Tolerance(10, (1 << 10) - 1), TileSimplification.MinimumDegrees, 1);
    }
}
