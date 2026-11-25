// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

public class LayerTileQueryTests
{
    [Theory]
    [InlineData(AllowedOperationMode.points, true, true, false, 0)]
    [InlineData(AllowedOperationMode.points, false, true, false, 0)]
    [InlineData(AllowedOperationMode.tracks, true, false, true, 0)]
    [InlineData(AllowedOperationMode.pointsandtracks, true, true, true, 12)]
    public void BuildsSharedPipelineForEachLayer(AllowedOperationMode mode, bool cluster, bool points, bool tracks, int threshold)
    {
        var query = VectorTileService.CreateLayerTileQuery(null, mode, cluster, 12);
        Assert.Contains("f.generation = l.active_id", query);
        Assert.Contains("f.layer = names.name", query);
        Assert.Contains("@mvt_layer", query);
        Assert.Equal(points && cluster, query.Contains("GROUP BY cell_x, cell_y"));
        Assert.DoesNotContain("ST_ClusterDBSCAN", query);
        Assert.Equal(tracks, query.Contains("ST_Simplify"));
        if (tracks)
            Assert.Contains($"@zoom >= {threshold}", query);
    }

    [Fact]
    public void ClusteringScansEveryPointOfTheTileOnlyWhenItClusters()
    {
        Assert.DoesNotContain("LIMIT CASE", VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, true, 12));
        Assert.DoesNotContain("LIMIT CASE", VectorTileService.CreateLayersTileQuery(null, AllowedOperationMode.points, true, 12));
        Assert.Contains("LIMIT CASE", VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, false, 12));
    }

    [Fact]
    public void ClusterSettingsDefaultToTheDatabrowserMap()
    {
        var query = VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, true, 12);
        Assert.Contains("@zoom <= 16", query);
        Assert.Contains("* 6 AS cells_per_axis", query);
        Assert.Equal(ClusterOptions.Default, new ClusterOptions());
    }

    [Theory]
    [InlineData(10, 9, 30)]
    [InlineData(50, 16, 6)]
    [InlineData(100, 3, 3)]
    [InlineData(200, 24, 2)]
    public void ClusterSettingsReachTheQuery(int radius, int maxZoom, int cells)
    {
        var options = new ClusterOptions(radius, maxZoom);
        Assert.Equal(cells, options.CellsPerTile);
        foreach (var query in new[]
        {
            VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, true, 12, options),
            VectorTileService.CreateLayersTileQuery(null, AllowedOperationMode.pointsandtracks, true, 12, options)
        })
        {
            Assert.Contains($"@zoom <= {maxZoom}", query);
            Assert.Contains($"* {cells} AS cells_per_axis", query);
        }
    }

    [Theory]
    [InlineData(9, 16)]
    [InlineData(201, 16)]
    [InlineData(50, -1)]
    [InlineData(50, 25)]
    public void ClusterSettingsOutsideTheirBoundsAreRejected(int radius, int maxZoom)
    {
        var options = new ClusterOptions(radius, maxZoom);
        Assert.False(options.IsValid);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, true, 12, options));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VectorTileService.CreateLayersTileQuery(null, AllowedOperationMode.points, true, 12, options));
    }

    [Theory]
    [InlineData("route_id,name", true)]
    [InlineData("Mapping['tirol.mapservices.eu'].id", true)]
    [InlineData("name'--", false)]
    [InlineData("na\nme", false)]
    [InlineData("name,,id", false)]
    [InlineData("name); DROP TABLE layer;--", false)]
    [InlineData("", false)]
    public void GenericSelectorsUseAnyPropertyWithSafePathSyntax(string selector, bool valid)
    {
        Assert.Equal(valid, VectorTileService.IsValidLayerSelector(selector));
        if (valid)
        {
            var query = VectorTileService.CreateLayerTileQuery(selector, AllowedOperationMode.points, false, 12);
            Assert.Contains("jsonb_build_object", query);
        }
        else
            Assert.Throws<ArgumentException>(() => VectorTileService.CreateLayerTileQuery(selector, AllowedOperationMode.points, false, 12));
    }

    [Theory]
    [InlineData(AllowedOperationMode.points, true)]
    [InlineData(AllowedOperationMode.points, false)]
    [InlineData(AllowedOperationMode.tracks, true)]
    [InlineData(AllowedOperationMode.pointsandtracks, true)]
    [InlineData(AllowedOperationMode.pointsandtracks, false)]
    public void MergedQueryReadsEveryKeyAndCarriesTheKey(AllowedOperationMode mode, bool cluster)
    {
        var query = VectorTileService.CreateLayersTileQuery(null, mode, cluster, 12);
        Assert.Contains("l.key = ANY(@keys)", query);
        Assert.Contains("f.generation = l.active_id", query);
        Assert.Contains("f.layer = names.name", query);
        Assert.Equal(mode != AllowedOperationMode.tracks && cluster, query.Contains("array_agg(key) AS key_list"));
        Assert.Equal(mode != AllowedOperationMode.tracks && cluster, query.Contains("to_json(per_key.key)"));
        Assert.Equal(mode != AllowedOperationMode.tracks && cluster, query.Contains("'key', key"));
        Assert.Contains(" key,", query);

        var single = VectorTileService.CreateLayerTileQuery(null, mode, cluster, 12);
        Assert.DoesNotContain("@keys", single);
        Assert.DoesNotContain(" key,", single);
        Assert.DoesNotContain("counts", single);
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

    [Fact]
    public void MergedQueryAppliesTheSelectorToFeaturesAndMembers()
    {
        var query = VectorTileService.CreateLayersTileQuery("route_id,nested.value", AllowedOperationMode.points, true, 12);
        Assert.Contains("jsonb_build_object('route_id', data->'route_id', 'nested.value', data->'nested'->'value')", query);
        Assert.Contains("jsonb_agg(data)->0", query);
        Assert.Throws<ArgumentException>(() =>
            VectorTileService.CreateLayersTileQuery("name'--", AllowedOperationMode.points, true, 12));
    }
}
