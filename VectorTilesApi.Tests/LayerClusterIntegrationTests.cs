// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerClusterIntegrationTests(PostgisApiFactory factory)
{
    private const int CellsPerTile = 6;
    private const int SpreadZoom = 8;
    private const int SpreadX = 136;
    private const int SpreadY = 90;
    private const int SpreadCount = 3000;

    private static string Key() => "cluster." + Guid.NewGuid().ToString("N");

    private static (double Lon, double Lat) WorldPosition(int z, double tileX, double tileY)
    {
        var n = Math.Pow(2, z);
        return (tileX / n * 360 - 180, Math.Atan(Math.Sinh(Math.PI * (1 - 2 * tileY / n))) * 180 / Math.PI);
    }

    private static (int X, int Y) TileOf(double lon, double lat, int z)
    {
        var n = Math.Pow(2, z);
        var latRad = lat * Math.PI / 180;
        return ((int)((lon + 180) / 360 * n), (int)((1 - Math.Log(Math.Tan(latRad) + 1 / Math.Cos(latRad)) / Math.PI) / 2 * n));
    }

    private static string Point(string id, double lon, double lat) => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer = "points", name = id },
        geometry = new { type = "Point", coordinates = new[] { lon, lat } }
    });

    private static IEnumerable<string> SpreadPoints(string prefix, int count, int seed)
    {
        var random = new Random(seed);
        var (west, north) = WorldPosition(SpreadZoom, SpreadX + 0.05, SpreadY + 0.05);
        var (east, south) = WorldPosition(SpreadZoom, SpreadX + 0.95, SpreadY + 0.95);
        for (var i = 0; i < count; i++)
            yield return Point($"{prefix}{i}", west + random.NextDouble() * (east - west), south + random.NextDouble() * (north - south));
    }

    private async Task LoadAsync(string key, IEnumerable<string> features)
    {
        var store = factory.Services.GetRequiredService<LayerStore>();
        var request = Guid.NewGuid();
        await store.BeginAsync(key, "v1", request, default);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", features)));
        var parsed = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream))
            parsed.Add(feature);
        Assert.True(await store.AppendAsync(key, "v1", request, parsed, default));
        Assert.True(await store.PublishAsync(key, request, default));
    }

    private async Task<List<Dictionary<string, object?>>> TileAsync(string path)
    {
        using var response = await factory.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // ReadLayers throws on a repeated layer name, so this also asserts one MVT layer per name.
        return MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync())["points"];
    }

    private Task<List<Dictionary<string, object?>>> SingleAsync(string key, int z, int x, int y, string query = "") =>
        TileAsync($"/api/tiles/layer/{key}/{z}/{x}/{y}.pbf?{query}");

    private Task<List<Dictionary<string, object?>>> MergedAsync(string keys, int z, int x, int y, string query = "") =>
        TileAsync($"/api/tiles/layers/{z}/{x}/{y}.pbf?keys={keys}&{query}");

    private static long Count(Dictionary<string, object?> feature) => Convert.ToInt64(feature["count"]);

    private static long Total(IEnumerable<Dictionary<string, object?>> features) => features.Sum(Count);

    private static void AssertMembersFollowTheCount(IEnumerable<Dictionary<string, object?>> features)
    {
        foreach (var feature in features)
        {
            var count = Count(feature);
            Assert.Equal(count > 1, feature["cluster"]);
            Assert.Equal(count == 1, feature.ContainsKey("data"));
            if (count is > 1 and <= 10)
                Assert.Equal(count, JsonDocument.Parse((string)feature["members"]!).RootElement.GetArrayLength());
            else
                Assert.False(feature.ContainsKey("members"));
        }
    }

    [Fact]
    public async Task LowZoomMergesEveryPointIntoFewLargeClusters()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", SpreadCount, 1));

        var features = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY);

        Assert.Equal(SpreadCount, Total(features));
        Assert.InRange(features.Count, 1, CellsPerTile * CellsPerTile);
        Assert.All(features, f => Assert.True(Count(f) > 10));
        AssertMembersFollowTheCount(features);

        var parent = await SingleAsync(key, 6, SpreadX / 4, SpreadY / 4);
        Assert.Equal(SpreadCount, Total(parent));
        Assert.InRange(parent.Count, 1, CellsPerTile * CellsPerTile);
    }

    [Fact]
    public async Task ClustersCarryNoDataWhateverTheSelector()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 200, 7));

        foreach (var selector in new[] { "", "jsonselector=name,layer" })
        {
            var features = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY, selector);
            Assert.Equal(200, Total(features));
            AssertMembersFollowTheCount(features);
        }
        var singles = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY, $"jsonselector=name&clustermaxzoom={SpreadZoom - 1}");
        Assert.Equal(200, singles.Count);
        Assert.All(singles, f => Assert.Contains("\"name\"", (string)f["data"]!));
    }

    [Fact]
    public async Task ZoomingInSplitsTheClustersAndKeepsEveryPoint()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", SpreadCount, 2));

        var low = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY);
        var children = new List<Dictionary<string, object?>>();
        foreach (var (dx, dy) in new[] { (0, 0), (1, 0), (0, 1), (1, 1) })
            children.AddRange(await SingleAsync(key, SpreadZoom + 1, SpreadX * 2 + dx, SpreadY * 2 + dy));

        Assert.Equal(SpreadCount, Total(children));
        Assert.True(children.Count > low.Count);
        AssertMembersFollowTheCount(children);
    }

    [Fact]
    public async Task ClusterRadiusSizesTheClusters()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", SpreadCount, 3));

        var fine = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY, "clusterradius=20");
        var defaults = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY);
        var coarse = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY, "clusterradius=200");

        Assert.True(fine.Count > defaults.Count);
        Assert.True(defaults.Count > coarse.Count);
        Assert.InRange(coarse.Count, 1, 4);
        Assert.All(new[] { fine, defaults, coarse }, features => Assert.Equal(SpreadCount, Total(features)));
    }

    [Fact]
    public async Task NoGridClusteringAboveTheClusterMaxZoom()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", SpreadCount, 4));

        var features = await SingleAsync(key, SpreadZoom, SpreadX, SpreadY, $"clustermaxzoom={SpreadZoom - 1}");

        Assert.Equal(SpreadCount, features.Count);
        Assert.All(features, f =>
        {
            Assert.Equal(1, Count(f));
            Assert.Equal(false, f["cluster"]);
            Assert.NotNull(f["data"]);
        });
    }

    [Fact]
    public async Task MergedTilesClusterAcrossKeysIntoOneMvtLayer()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, SpreadPoints("a", SpreadCount / 2, 5));
        await LoadAsync(second, SpreadPoints("b", SpreadCount / 2, 6));

        var features = await MergedAsync($"{first},{second}", SpreadZoom, SpreadX, SpreadY);

        Assert.Equal(SpreadCount, Total(features));
        Assert.InRange(features.Count, 1, CellsPerTile * CellsPerTile);
        var bothKeys = string.Join(",", new[] { first, second }.Order(StringComparer.Ordinal));
        Assert.All(features, f => Assert.Equal(bothKeys, (string)f["key"]!));
        AssertMembersFollowTheCount(features);
    }

    private static Dictionary<string, long> CountsOf(Dictionary<string, object?> feature) =>
        JsonSerializer.Deserialize<Dictionary<string, long>>((string)feature["counts"]!)!;

    [Fact]
    public async Task MergedClustersCarryTheirMemberCountPerKeyAndTheyAddUpToTheCount()
    {
        var accommodation = Key();
        var parking = Key();
        var empty = Key();
        await LoadAsync(accommodation, SpreadPoints("a", 2000, 11));
        await LoadAsync(parking, SpreadPoints("b", 600, 12));
        await LoadAsync(empty, []);

        var features = await MergedAsync($"{accommodation},{parking},{empty}", SpreadZoom, SpreadX, SpreadY);

        Assert.Equal(2600, Total(features));
        Assert.All(features, f =>
        {
            var counts = CountsOf(f);
            Assert.Equal(Count(f), counts.Values.Sum());
            Assert.All(counts.Keys, k => Assert.Contains(k, new[] { accommodation, parking }));
            Assert.All(counts.Values, n => Assert.True(n > 0));
            Assert.Equal(string.Join(",", counts.Keys.Order(StringComparer.Ordinal)), (string)f["key"]!);
        });
        Assert.Equal(2000, features.Sum(f => CountsOf(f).GetValueOrDefault(accommodation)));
        Assert.Equal(600, features.Sum(f => CountsOf(f).GetValueOrDefault(parking)));
        Assert.Contains(features, f => CountsOf(f).Count == 2);
        AssertMembersFollowTheCount(features);
    }

    [Fact]
    public async Task ACellOfOneKeyStillSaysWhichKeyAndASinglePointHasNoCounts()
    {
        var (z, x, y) = (16, 34834, 23183);
        var (lon, lat) = WorldPosition(z, x + 2.2 / CellsPerTile, y + 3.5 / CellsPerTile);
        var (farLon, farLat) = WorldPosition(z, x + 5.2 / CellsPerTile, y + 0.5 / CellsPerTile);
        var first = Key();
        var second = Key();
        await LoadAsync(first, [Point("a", lon, lat), Point("b", lon + 0.0001, lat), Point("c", lon, lat + 0.0001)]);
        await LoadAsync(second, [Point("d", farLon, farLat)]);

        var features = await MergedAsync($"{first},{second}", z, x, y);

        var cluster = Assert.Single(features, f => Count(f) > 1);
        Assert.Equal(3, Count(cluster));
        Assert.Equal(new Dictionary<string, long> { [first] = 3 }, CountsOf(cluster));
        Assert.Equal(first, cluster["key"]);
        var single = Assert.Single(features, f => Count(f) == 1);
        Assert.Equal(second, single["key"]);
        Assert.False(single.ContainsKey("counts"));
    }

    [Fact]
    public async Task CountsKeepTheMembersCapAndDescribeEveryMember()
    {
        var (lon, lat) = WorldPosition(14, 8708.5, 5795.5);
        var first = Key();
        var second = Key();
        await LoadAsync(first, Enumerable.Range(0, 6).Select(i => Point($"a{i}", lon, lat)));
        await LoadAsync(second, Enumerable.Range(0, 4).Select(i => Point($"b{i}", lon, lat)));
        var third = Key();
        await LoadAsync(third, [Point("c", lon, lat)]);

        var listed = Assert.Single(await MergedAsync($"{first},{second}", 14, 8708, 5795));
        Assert.Equal(10, Count(listed));
        Assert.Equal(10, JsonDocument.Parse((string)listed["members"]!).RootElement.GetArrayLength());
        Assert.Equal(new Dictionary<string, long> { [first] = 6, [second] = 4 }, CountsOf(listed));

        var capped = Assert.Single(await MergedAsync($"{first},{second},{third}", 14, 8708, 5795));
        Assert.Equal(11, Count(capped));
        Assert.False(capped.ContainsKey("members"));
        Assert.Equal(new Dictionary<string, long> { [first] = 6, [second] = 4, [third] = 1 }, CountsOf(capped));
    }

    [Fact]
    public async Task SingleKeyTilesAndUnclusteredTilesCarryNoCounts()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, SpreadPoints("a", 500, 13));
        await LoadAsync(second, SpreadPoints("b", 500, 14));

        Assert.All(await SingleAsync(first, SpreadZoom, SpreadX, SpreadY), f => Assert.False(f.ContainsKey("counts")));
        var singles = await MergedAsync($"{first},{second}", SpreadZoom, SpreadX, SpreadY, "enableclustering=false");
        Assert.Equal(1000, singles.Count);
        Assert.All(singles, f => Assert.False(f.ContainsKey("counts")));
    }

    [Fact]
    public async Task MergedTilesHonourClusterRadiusAndClusterMaxZoom()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, SpreadPoints("a", SpreadCount / 2, 15));
        await LoadAsync(second, SpreadPoints("b", SpreadCount / 2, 16));
        var keys = $"{first},{second}";

        var fine = await MergedAsync(keys, SpreadZoom, SpreadX, SpreadY, "clusterradius=20");
        var defaults = await MergedAsync(keys, SpreadZoom, SpreadX, SpreadY);
        var coarse = await MergedAsync(keys, SpreadZoom, SpreadX, SpreadY, "clusterradius=200");

        Assert.True(fine.Count > defaults.Count);
        Assert.True(defaults.Count > coarse.Count);
        Assert.InRange(coarse.Count, 1, 4);
        Assert.All(new[] { fine, defaults, coarse }, features =>
        {
            Assert.Equal(SpreadCount, Total(features));
            Assert.All(features.Where(f => Count(f) > 1), f => Assert.Equal(Count(f), CountsOf(f).Values.Sum()));
        });

        var singles = await MergedAsync(keys, SpreadZoom, SpreadX, SpreadY, $"clustermaxzoom={SpreadZoom - 1}");
        Assert.Equal(SpreadCount, singles.Count);
        Assert.All(singles, f => Assert.False(f.ContainsKey("counts")));
    }

    [Fact]
    public async Task ClusterSitsAtTheMeanPositionOfItsMembers()
    {
        var (z, x, y) = (16, 34834, 23183);
        var (lon, lat) = WorldPosition(z, x + 2.2 / CellsPerTile, y + 3.5 / CellsPerTile);
        var key = Key();
        await LoadAsync(key, [Point("a", lon, lat), Point("b", lon + 0.0002, lat)]);

        var cluster = Assert.Single(await SingleAsync(key, z, x, y));

        Assert.Equal(2, Count(cluster));
        var expectedX = ((lon + 0.0001 + 180) / 360 * Math.Pow(2, z) - x) * 4096;
        Assert.InRange((long)cluster["$x"]! - expectedX, -2, 2);
    }

    [Fact]
    public async Task OnlyIdenticalPointsStayMergedAboveTheClusterMaxZoom()
    {
        var key = Key();
        var (lon, lat) = WorldPosition(16, 34834 + 2.2 / CellsPerTile, 23183 + 3.5 / CellsPerTile);
        await LoadAsync(key,
        [
            Point("a", lon, lat), Point("b", lon + 0.00005, lat),
            Point("d", lon + 0.0004, lat), Point("e", lon + 0.0004, lat)
        ]);
        var (x16, y16) = TileOf(lon, lat, 16);
        var (x17, y17) = TileOf(lon, lat, 17);

        var grid = Assert.Single(await SingleAsync(key, 16, x16, y16));
        Assert.Equal(4, Count(grid));

        var above = await SingleAsync(key, 17, x17, y17);
        Assert.Equal(3, above.Count);
        var merged = Assert.Single(above, f => Count(f) > 1);
        Assert.Equal(2, Count(merged));
        Assert.Equal(new[] { "d", "e" }, JsonDocument.Parse((string)merged["members"]!).RootElement.EnumerateArray()
            .Select(m => m.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(above.Where(f => Count(f) == 1), f => Assert.Equal(false, f["cluster"]));

        var raised = await SingleAsync(key, 17, x17, y17, "clustermaxzoom=17");
        Assert.Equal(2, raised.Count);
        Assert.Equal(new long[] { 2, 2 }, raised.Select(Count).Order());
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task MembersAreListedUpToTenPoints(int count, bool listed)
    {
        var key = Key();
        var (lon, lat) = WorldPosition(14, 8708.5, 5795.5);
        await LoadAsync(key, Enumerable.Range(0, count).Select(i => Point($"m{i}", lon, lat)));

        var cluster = Assert.Single(await SingleAsync(key, 14, 8708, 5795));

        Assert.Equal(count, Count(cluster));
        Assert.Equal(listed, cluster.ContainsKey("members"));
    }

    [Fact]
    public async Task ReloadingALayerShowsTheNewVersionDespiteTheTileCache()
    {
        var key = Key();
        var (lon, lat) = WorldPosition(14, 8708.5, 5795.5);
        await LoadAsync(key, [Point("one", lon, lat)]);
        Assert.Equal(1, Total(await SingleAsync(key, 14, 8708, 5795)));
        Assert.Equal(1, Total(await SingleAsync(key, 14, 8708, 5795)));

        await LoadAsync(key, [Point("one", lon, lat), Point("two", lon + 0.001, lat)]);

        Assert.Equal(2, Total(await SingleAsync(key, 14, 8708, 5795)));
    }

    [Theory]
    [InlineData("clusterradius=9")]
    [InlineData("clusterradius=201")]
    [InlineData("clustermaxzoom=-1")]
    [InlineData("clustermaxzoom=25")]
    [InlineData("clusterradius=wide")]
    public async Task ClusterSettingsOutsideTheirBoundsAreRejected(string query)
    {
        var client = factory.CreateClient();
        foreach (var path in new[]
        {
            $"/api/tiles/layer/some.key/10/544/362.pbf?{query}",
            $"/api/tiles/layers/10/544/362.pbf?keys=some.key&{query}",
            $"/api/tiles/odhactivitypoi/10/544/362.pbf?{query}"
        })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }
}
