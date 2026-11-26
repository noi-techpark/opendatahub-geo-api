// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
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
        await store.BeginAsync(key, "v1", request, [], default);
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

    private async Task<List<Dictionary<string, object?>>> AnyTileAsync(string path)
    {
        using var response = await factory.CreateClient().GetAsync(path);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return [];
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync()).GetValueOrDefault("points") ?? [];
    }

    private LayerStore NewStore(int cacheSeconds, long maxBytes = 64L * 1024 * 1024) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PG_CONNECTION"] = factory.ConnectionString,
            ["GEO_TILE_CACHE_SECONDS"] = cacheSeconds.ToString(),
            ["GEO_TILE_CACHE_MAX_BYTES"] = maxBytes.ToString()
        }).Build());

    [Theory]
    [InlineData(14, 8708, 5795)]
    [InlineData(17, 69664, 46360)]
    [InlineData(10, 544, 362)]
    public async Task APointOnATileEdgeIsCountedByExactlyOneTile(int z, int x, int y)
    {
        var edgeLon = WorldPosition(z, x + 1, y).Lon;
        var edgeLat = WorldPosition(z, x, y + 1).Lat;
        var points = new List<string> { Point("corner", edgeLon, edgeLat), Point("corner-twin", edgeLon, edgeLat) };
        foreach (var f in new[] { 0.1, 0.3, 0.5, 0.7, 0.9 })
        {
            points.Add(Point($"v{f}", edgeLon, WorldPosition(z, x, y + f).Lat));
            points.Add(Point($"h{f}", WorldPosition(z, x + f, y).Lon, edgeLat));
        }
        var key = Key();
        var other = Key();
        await LoadAsync(key, points);
        await LoadAsync(other, [Point("o", edgeLon, WorldPosition(z, x, y + 0.5).Lat)]);

        foreach (var query in new[] { "", "clusterradius=10", "clusterradius=200", "clustermaxzoom=9", "clustermaxzoom=24" })
        {
            var single = 0L;
            var merged = 0L;
            foreach (var (dx, dy) in new[] { (0, 0), (1, 0), (0, 1), (1, 1) })
            {
                single += Total(await AnyTileAsync($"/api/tiles/layer/{key}/{z}/{x + dx}/{y + dy}.pbf?{query}"));
                merged += Total(await AnyTileAsync($"/api/tiles/layers/{z}/{x + dx}/{y + dy}.pbf?keys={key},{other}&{query}"));
            }
            Assert.Equal(points.Count, single);
            Assert.Equal(points.Count + 1, merged);
        }
    }

    private static string MultiPoint(string id, params (double Lon, double Lat)[] parts) => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer = "points", name = id },
        geometry = new { type = "MultiPoint", coordinates = parts.Select(p => new[] { p.Lon, p.Lat }).ToArray() }
    });

    [Fact]
    public async Task AMultiPointIsOneClusterMemberAtItsCentroid()
    {
        var first = WorldPosition(14, 8708.2, 5795.3);
        var last = WorldPosition(14, 8708.4, 5795.5);
        var near = WorldPosition(14, 8708.3001, 5795.4);
        var key = Key();
        await LoadAsync(key, [MultiPoint("m", first, last), Point("p", near.Lon, near.Lat)]);

        var cluster = Assert.Single(await SingleAsync(key, 14, 8708, 5795));
        Assert.Equal(2, Count(cluster));
        var merged = Assert.Single(await MergedAsync(key, 14, 8708, 5795));
        Assert.Equal(new Dictionary<string, long> { [key] = 2 }, CountsOf(merged));

        var alone = await SingleAsync(key, 14, 8708, 5795, "clustermaxzoom=13");
        Assert.Equal(2, alone.Count);
        var centroid = Assert.Single(alone, f => (string)f["data"]! == "m");
        Assert.InRange((long)centroid["$x"]! - 0.3 * 4096, -2, 2);
        Assert.InRange((long)centroid["$y"]! - 0.4 * 4096, -2, 2);
    }

    [Fact]
    public async Task AMultiPointBelongsToTheTileOfItsCentroidEvenWhenNoPartIsThere()
    {
        var (z, x, y) = (14, 8708, 5795);
        var first = WorldPosition(z, x + 0.9, y + 0.5);
        var last = WorldPosition(z, x + 2.4, y + 0.5);
        var key = Key();
        await LoadAsync(key, [MultiPoint("m", first, last)]);

        var counts = new List<long>();
        foreach (var dx in new[] { -1, 0, 1, 2, 3 })
            counts.Add(Total(await AnyTileAsync($"/api/tiles/layer/{key}/{z}/{x + dx}/{y}.pbf")));

        Assert.Equal(new long[] { 0, 0, 1, 0, 0 }, counts);
    }

    [Fact]
    public async Task MergedTilesAreServedFromTheCacheUntilTheLayerChanges()
    {
        var key = Key();
        var (lon, lat) = WorldPosition(14, 8708.5, 5795.5);
        await LoadAsync(key, [Point("one", lon, lat)]);
        var store = factory.Services.GetRequiredService<LayerStore>();
        var path = $"/api/tiles/layers/14/8708/5795.pbf?keys={key}";

        Assert.Equal(1, Total(await AnyTileAsync(path)));
        var renders = store.TileRenders;
        Assert.Equal(1, Total(await AnyTileAsync(path)));
        Assert.Equal(renders, store.TileRenders);

        var request = Guid.NewGuid();
        await store.BeginAsync(key, "v2", request, [], default);
        Assert.Equal(1, Total(await AnyTileAsync(path)));
        Assert.True(await store.AppendAsync(key, "v2", request,
            [await ParsedAsync(Point("two", lon + 0.001, lat)), await ParsedAsync(Point("three", lon + 0.002, lat))], default));
        Assert.Equal(1, Total(await AnyTileAsync(path)));
        Assert.True(await store.PublishAsync(key, request, default));
        Assert.Equal(2, Total(await AnyTileAsync(path)));

        await LoadAsync(key, [Point("a", lon, lat), Point("b", lon + 0.001, lat), Point("c", lon + 0.002, lat)]);
        Assert.Equal(3, Total(await AnyTileAsync(path)));

        await store.DeleteAsync(key, default);
        Assert.Empty(await AnyTileAsync(path));
    }

    [Fact]
    public async Task ATileOfAKeyThatIsStillLoadingForTheFirstTimeIsEmptyAndNotCached()
    {
        var key = Key();
        var (lon, lat) = WorldPosition(14, 8708.5, 5795.5);
        var store = factory.Services.GetRequiredService<LayerStore>();
        var request = Guid.NewGuid();
        await store.BeginAsync(key, "v1", request, [], default);
        var path = $"/api/tiles/layers/14/8708/5795.pbf?keys={key}";

        Assert.Empty(await AnyTileAsync(path));
        Assert.True(await store.AppendAsync(key, "v1", request, [await ParsedAsync(Point("p", lon, lat))], default));
        Assert.Empty(await AnyTileAsync(path));
        Assert.True(await store.PublishAsync(key, request, default));

        Assert.Equal(1, Total(await AnyTileAsync(path)));
    }

    private static async Task<LayerFeature> ParsedAsync(string feature)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(feature));
        await foreach (var parsed in GeoJsonSequenceParser.ReadAsync(stream))
            return parsed;
        throw new InvalidOperationException("No feature parsed.");
    }

    [Fact]
    public async Task WithTheCacheSwitchedOffEveryRequestRendersTheTile()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 50, 21));
        using var store = NewStore(0);

        for (var i = 0; i < 3; i++)
            Assert.NotEmpty(await store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, AllowedOperationMode.points, true, 12, null, null, default));

        Assert.Equal(3, store.TileRenders);
        Assert.Equal((0, 0), store.TileCacheUsage);
    }

    [Fact]
    public async Task TheCacheHoldsNoMoreThanItsSizeLimitAndCountsKeysAndOverheadToo()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 400, 22));
        using var store = NewStore(60, 20_000);

        var tile = await store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, AllowedOperationMode.points, true, 12, null, null, default);
        var (entries, bytes) = store.TileCacheUsage;
        Assert.Equal(1, entries);
        Assert.True(bytes >= tile.Length + 2 * 64, $"{bytes} bytes for a tile of {tile.Length}");

        for (var radius = 10; radius <= 200; radius += 5)
            await store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, AllowedOperationMode.points, true, 12, new ClusterOptions(radius), null, default);
        Assert.InRange(store.TileCacheUsage.Bytes, 1, 20_000);
        Assert.True(store.TileCacheUsage.Entries < 20);
    }

    [Fact]
    public async Task EquivalentRequestsShareOneCacheEntry()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 100, 23));
        using var store = NewStore(60);

        Task<byte[]> Get(int track, ClusterOptions? options, AllowedOperationMode mode = AllowedOperationMode.points) =>
            store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, mode, true, track, options, null, default);
        await Get(12, null);
        await Get(3, null);
        await Get(12, new ClusterOptions(50, 20));
        await Get(12, new ClusterOptions(52));
        Assert.Equal(1, store.TileRenders);

        await Get(12, new ClusterOptions(200));
        await Get(12, new ClusterOptions(50, SpreadZoom - 1));
        Assert.Equal(3, store.TileRenders);
        await Get(3, null, AllowedOperationMode.pointsandtracks);
        await Get(4, null, AllowedOperationMode.pointsandtracks);
        Assert.Equal(5, store.TileRenders);
    }

    [Fact]
    public async Task ConcurrentMissesShareOneRender()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 20_000, 24));
        using var store = NewStore(60);

        var tiles = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, AllowedOperationMode.points, true, 12, null, null, default)));

        Assert.Equal(1, store.TileRenders);
        Assert.All(tiles, tile => Assert.Equal(tiles[0], tile));
        Assert.NotEmpty(tiles[0]);
    }

    [Fact]
    public async Task ACancelledCallerDoesNotFailTheOthersSharingItsRender()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 20_000, 25));
        using var store = NewStore(60);
        using var cancel = new CancellationTokenSource();

        var cancelled = store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, AllowedOperationMode.points, true, 12, null, null, cancel.Token);
        var other = store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY, null, AllowedOperationMode.points, true, 12, null, null, default);
        cancel.CancelAfter(1);

        Assert.NotEmpty(await other);
        await Task.WhenAny(cancelled);
    }

    [Fact]
    public async Task ManyLongKeysYieldCountsWithinTheDocumentedBound()
    {
        var (lon, lat) = WorldPosition(14, 8708.58, 5795.58);
        var keys = Enumerable.Range(0, LayerKey.MaxListLength)
            .Select(i => (Guid.NewGuid().ToString("N")[..10] + i.ToString("D3") + new string('k', LayerKey.MaxLength))[..LayerKey.MaxLength])
            .ToList();
        for (var i = 0; i < keys.Count; i++)
            await LoadAsync(keys[i], Enumerable.Range(0, 3).Select(n => Point($"p{n}", lon + n * 0.00001, lat)));

        var cluster = Assert.Single(await MergedAsync(string.Join(",", keys), 14, 8708, 5795));

        var counts = CountsOf(cluster);
        Assert.Equal(300, Count(cluster));
        Assert.Equal(LayerKey.MaxListLength, counts.Count);
        Assert.All(counts.Values, n => Assert.Equal(3, n));
        var text = (string)cluster["counts"]!;
        Assert.All(keys, k => Assert.Equal(LayerKey.MaxLength, k.Length));
        Assert.Equal(LayerKey.MaxListLength * (LayerKey.MaxLength + 2 + 1 + 1) + (LayerKey.MaxListLength - 1) + 2, text.Length);
        Assert.True(text.Length <= LayerKey.MaxCountsLength);
        Assert.Equal(keys.Order(StringComparer.Ordinal), counts.Keys);
        Assert.Equal(string.Join(",", keys.Order(StringComparer.Ordinal)), (string)cluster["key"]!);
    }

    [Fact]
    public async Task KeysLongerThanTheLimitAreRejected()
    {
        var tooLong = new string('a', LayerKey.MaxLength + 1);
        var client = factory.CreateClient();

        using var merged = await client.GetAsync($"/api/tiles/layers/10/544/362.pbf?keys=ok,{tooLong}");
        using var single = await client.GetAsync($"/api/tiles/layer/{tooLong}/10/544/362.pbf");

        Assert.Equal(HttpStatusCode.BadRequest, merged.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, single.StatusCode);
        Assert.True(LayerKey.IsValid(new string('a', LayerKey.MaxLength)));
    }

    [Fact]
    public async Task ThousandsOfSmallCellsAreAggregatedOnceAndFast()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, SpreadPoints("a", 2500, 31));
        await LoadAsync(second, SpreadPoints("b", 2500, 32));
        var keys = $"{first},{second}";

        foreach (var query in new[] { "clusterradius=10", "clusterradius=10&jsonselector=name", "clustermaxzoom=7", "clustermaxzoom=7&jsonselector=name" })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var merged = await MergedAsync(keys, SpreadZoom, SpreadX, SpreadY, query);
            var single = await SingleAsync(first, SpreadZoom, SpreadX, SpreadY, query);
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{query}: {watch.Elapsed}");
            Assert.Equal(5000, Total(merged));
            Assert.Equal(2500, Total(single));
            Assert.All(merged.Where(f => Count(f) > 1), f => Assert.Equal(Count(f), CountsOf(f).Values.Sum()));
            AssertMembersFollowTheCount(merged);
            AssertMembersFollowTheCount(single);
        }
        Assert.Equal(5000, (await MergedAsync(keys, SpreadZoom, SpreadX, SpreadY, "clustermaxzoom=7")).Count);
    }

    [Fact]
    public async Task ClusterOutputIsInAStableOrder()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, SpreadPoints("a", 800, 33));
        await LoadAsync(second, SpreadPoints("b", 800, 34));
        using var store = NewStore(0);

        async Task<byte[]> Render() => await store.GetMergedTileAsync([first, second], SpreadZoom, SpreadX, SpreadY, null,
            AllowedOperationMode.points, true, 12, new ClusterOptions(20), null, default);
        var once = await Render();

        Assert.Equal(once, await Render());
        var ids = MvtReader.ReadLayers(once)["points"].Select(f => (string)f["id"]!).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
    }

    public static IEnumerable<object[]> ClusterSettings() =>
        [[""], ["enableclustering=false"], ["clusterradius=10"], ["clustermaxzoom=0"]];

    private async Task AssertEveryPointInItsOwnTile(string[] keys, int z, (string Id, double Lon, double Lat)[] points, string query)
    {
        var n = 1 << z;
        foreach (var tile in points.GroupBy(p => (X: Math.Min(n - 1, TileOf(p.Lon, p.Lat, z).X), Y: Math.Min(n - 1, TileOf(p.Lon, p.Lat, z).Y))))
        {
            var (x, y) = tile.Key;
            var mine = tile.Count(p => p.Id.StartsWith(keys[0], StringComparison.Ordinal));
            var single = await AnyTileAsync($"/api/tiles/layer/{keys[0]}/{z}/{x}/{y}.pbf?{query}");
            var merged = await AnyTileAsync($"/api/tiles/layers/{z}/{x}/{y}.pbf?keys={string.Join(',', keys)}&{query}");
            Assert.True(Total(single) == mine, $"[{query}] z{z} {x}/{y} single: {Total(single)} of {mine}");
            Assert.True(Total(merged) == tile.Count(), $"[{query}] z{z} {x}/{y} merged: {Total(merged)} of {tile.Count()}");
        }
    }

    [Theory]
    [MemberData(nameof(ClusterSettings))]
    public async Task TilesAtTheEdgesOfTheWorldKeepTheirPoints(string query)
    {
        var key = Key();
        var other = Key();
        (string Id, double Lon, double Lat)[] points =
        [
            (key + "nw", -100, 40), (key + "ne", 100, 40), (key + "sw", -100, -40), (key + "se", 100, -40),
            (key + "w", -180, 10), (key + "e", 180, 10), (key + "far-w", -179.9, -60), (key + "far-e", 179.9, 60),
            (key + "fiji", 178.0, -17.7), (key + "anchorage", -149.9, 61.2), (key + "tonga", -175.2, -21.1),
            (other + "ne", 100, 41), (other + "east", 179.99, 46.5)
        ];
        await LoadAsync(key, points.Where(p => p.Id.StartsWith(key)).Select(p => Point(p.Id, p.Lon, p.Lat)));
        await LoadAsync(other, points.Where(p => p.Id.StartsWith(other)).Select(p => Point(p.Id, p.Lon, p.Lat)));

        foreach (var z in new[] { 1, 2, 6, 8 })
            await AssertEveryPointInItsOwnTile([key, other], z, points, query);

        var world = await AnyTileAsync($"/api/tiles/layers/0/0/0.pbf?keys={key},{other}&{query}");
        Assert.Equal(points.Length, Total(world));
        Assert.Equal(points.Count(p => p.Id.StartsWith(key)), Total(await AnyTileAsync($"/api/tiles/layer/{key}/0/0/0.pbf?{query}")));
    }

    [Fact]
    public async Task AbandonedRendersStopAndOnlyTheLastWaiterStopsASharedOne()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 60_000, 41));
        using var store = new LayerStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PG_CONNECTION"] = factory.ConnectionString,
            ["GEO_TILE_CACHE_SECONDS"] = "60",
            ["GEO_TILE_RENDER_CONCURRENCY"] = "2"
        }).Build());

        Task<byte[]> Get(string selector, CancellationToken token) => store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY,
            selector, AllowedOperationMode.points, true, 12, null, null, token);

        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var a = Get("name", first.Token);
        var b = Get("name", second.Token);
        await Task.Delay(50);
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        Assert.Equal(1, store.InFlightRenders);
        Assert.NotEmpty(await b);

        var cancelled = Enumerable.Range(0, 12).Select(i =>
        {
            var cts = new CancellationTokenSource(30);
            return (Task: Get("name" + new string('x', i + 1), cts.Token), cts);
        }).ToList();
        foreach (var (task, _) in cancelled)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (store.InFlightRenders > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(0, store.InFlightRenders);
        await using var connection = new Npgsql.NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        long Running()
        {
            using var command = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE state = 'active' AND query LIKE '%layer_feature%' AND pid <> pg_backend_pid()", connection);
            return (long)command.ExecuteScalar()!;
        }
        deadline = DateTime.UtcNow.AddSeconds(3);
        while (Running() > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Equal(0, Running());
        Assert.True(store.TileRenders <= 1 + 2 + 2, $"{store.TileRenders} renders started for 13 requests behind 2 slots");
        Assert.Equal(1, store.TileCacheUsage.Entries);
        foreach (var (_, cts) in cancelled)
            cts.Dispose();
    }

    [Fact]
    public async Task TileRendersAreCappedByTheSlotLimit()
    {
        var key = Key();
        await LoadAsync(key, SpreadPoints("p", 30_000, 42));
        using var store = new LayerStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PG_CONNECTION"] = factory.ConnectionString,
            ["GEO_TILE_CACHE_SECONDS"] = "0",
            ["GEO_TILE_RENDER_CONCURRENCY"] = "2"
        }).Build());

        var tiles = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => store.GetMergedTileAsync([key], SpreadZoom, SpreadX, SpreadY,
            "name" + new string('x', i), AllowedOperationMode.points, true, 12, null, null, default)));

        Assert.All(tiles, tile => Assert.NotEmpty(tile));
        Assert.Equal(8, store.TileRenders);
        Assert.Equal(2, store.RenderConcurrency.Peak);
        Assert.Equal(0, store.RenderConcurrency.Active);
    }
}
