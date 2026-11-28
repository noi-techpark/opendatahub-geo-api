// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

public class LayerTileRequestTests
{
    private static string? Error(int z = 10, int x = 544, int y = 362, string? selector = null,
        AllowedOperationMode mode = AllowedOperationMode.points, int track = 12, int radius = 50, int maxZoom = 16,
        string? filter = null) =>
        TileRequest.Create(["a"], true, z, x, y, selector, mode, true, track, radius, maxZoom, filter).Error;

    [Fact]
    public void BothEndpointsAcceptTheSameRanges()
    {
        Assert.Null(Error());
        Assert.Null(Error(z: 24, x: (1 << 24) - 1, y: 0));
        Assert.Null(Error(z: 0, x: 0, y: 0, track: 22, radius: 200, maxZoom: 24));
        Assert.Null(Error(radius: 10, maxZoom: 0, mode: AllowedOperationMode.pointsandtracks, track: 0));
    }

    [Theory]
    [InlineData(25, 0, 0)]
    [InlineData(-1, 0, 0)]
    [InlineData(2, 4, 0)]
    [InlineData(2, 0, 4)]
    [InlineData(2, -1, 0)]
    public void TileCoordinatesOutsideTheZoomAreRejected(int z, int x, int y) => Assert.NotNull(Error(z, x, y));

    [Theory]
    [InlineData(9, 16)]
    [InlineData(201, 16)]
    [InlineData(50, -1)]
    [InlineData(50, 25)]
    public void ClusterSettingsOutsideTheirBoundsAreRejected(int radius, int maxZoom)
    {
        Assert.False(new ClusterOptions(radius, maxZoom).IsValid);
        Assert.NotNull(Error(radius: radius, maxZoom: maxZoom));
    }

    [Fact]
    public void ModeTrackZoomAndFilterAreValidated()
    {
        Assert.NotNull(Error(mode: (AllowedOperationMode)99));
        Assert.NotNull(Error(track: -1));
        Assert.NotNull(Error(track: 23));
        Assert.NotNull(Error(filter: "origin"));
        var (request, _) = TileRequest.Create(["a"], false, 10, 544, 362, null, AllowedOperationMode.points, true, 12, 50, 16,
            "origin:A22|B;active:true");
        Assert.Equal("active:true;origin:A22|B", request!.Filter!.Canonical);
    }

    [Theory]
    [InlineData(10, 9, 30)]
    [InlineData(50, 16, 6)]
    [InlineData(100, 3, 3)]
    [InlineData(200, 24, 2)]
    public void ClusterRadiusSetsTheCellsPerTile(int radius, int maxZoom, int cells) =>
        Assert.Equal(cells, new ClusterOptions(radius, maxZoom).CellsPerTile);

    [Fact]
    public void ClusterSettingsDefaultToTheDatabrowserMap() =>
        Assert.Equal(new ClusterOptions(50, 16), ClusterOptions.Default);

    [Theory]
    [InlineData("route_id,name", true)]
    [InlineData("Mapping['tirol.mapservices.eu'].id", true)]
    [InlineData("name'--", false)]
    [InlineData("na\nme", false)]
    [InlineData("name,,id", false)]
    [InlineData("name); DROP TABLE layer;--", false)]
    [InlineData("", false)]
    public void SelectorsUseAnyPropertyWithSafePathSyntax(string selector, bool valid)
    {
        Assert.Equal(valid, JsonSelector.IsValid(selector));
        Assert.Equal(valid, Error(selector: selector) == null);
    }

    [Theory]
    [InlineData("a", new[] { "a" })]
    [InlineData("sta-public-transport.gtfs-static,b.c,a", new[] { "sta-public-transport.gtfs-static", "b.c", "a" })]
    [InlineData("a,b,a", new[] { "a", "b" })]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("a,,b", null)]
    [InlineData(",a", null)]
    [InlineData("a,", null)]
    [InlineData("A", null)]
    [InlineData("a b", null)]
    [InlineData("a;b", null)]
    public void KeyListsAreValidatedAndDeduplicated(string? keys, string[]? expected) =>
        Assert.Equal(expected, LayerKey.ParseList(keys));

    [Fact]
    public void KeyListsHoldAtMostAHundredKeys()
    {
        Assert.Equal(100, LayerKey.ParseList(string.Join(",", Enumerable.Range(0, 100).Select(i => $"k{i}")))!.Length);
        Assert.Null(LayerKey.ParseList(string.Join(",", Enumerable.Range(0, 101).Select(i => $"k{i}"))));
    }
}
