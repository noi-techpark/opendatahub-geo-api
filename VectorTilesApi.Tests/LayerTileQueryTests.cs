// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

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
        Assert.Equal(points && cluster, query.Contains("ST_ClusterDBSCAN"));
        Assert.Equal(tracks, query.Contains("ST_Simplify"));
        if (tracks)
            Assert.Contains($"@zoom >= {threshold}", query);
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
}
