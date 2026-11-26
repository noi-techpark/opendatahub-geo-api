// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerMergeIntegrationTests(PostgisApiFactory factory)
{
    private const string HighTile = "14/8708/5795";
    private const string LowTile = "10/544/362";

    private static string Key() => "merge." + Guid.NewGuid().ToString("N");

    private static string Point(string id, string layer, double lon = 11.35, double lat = 46.5) => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer, name = id, route_id = "R-" + id, nested = new { value = id.Length } },
        geometry = new { type = "Point", coordinates = new[] { lon, lat } }
    });

    private static string Line(string id, string layer) => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer, name = id },
        geometry = new { type = "LineString", coordinates = new[] { new[] { 11.34, 46.5 }, new[] { 11.36, 46.5 } } }
    });

    private async Task LoadAsync(string key, params string[] features)
    {
        var store = factory.Services.GetRequiredService<LayerStore>();
        var request = Guid.NewGuid();
        await store.BeginAsync(key, "v1", request, [], default);
        Assert.True(await store.AppendAsync(key, "v1", request, await ParseAsync(string.Join("\n", features)), default));
        Assert.True(await store.PublishAsync(key, request, default));
    }

    private static async Task<List<LayerFeature>> ParseAsync(string sequence)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sequence));
        var features = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream))
            features.Add(feature);
        return features;
    }

    private async Task<Dictionary<string, List<Dictionary<string, object?>>>> MergedAsync(string keys, string tile = HighTile,
        string query = "")
    {
        using var response = await factory.CreateClient().GetAsync($"/api/tiles/layers/{tile}.pbf?keys={keys}{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.mapbox-vector-tile", response.Content.Headers.ContentType?.MediaType);
        // ReadLayers throws on a repeated layer name, so this also asserts one MVT layer per name.
        return MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync());
    }

    private async Task<Dictionary<string, List<Dictionary<string, object?>>>> SingleAsync(string key, string tile, string query)
    {
        using var response = await factory.CreateClient().GetAsync($"/api/tiles/layer/{key}/{tile}.pbf?{query.TrimStart('&')}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task KeysSharingALayerNameAreMergedIntoOneMvtLayerWithTheirKey()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, Point("a1", "stops"), Point("a2", "stops", 11.351), Line("shape", "shapes"));
        await LoadAsync(second, Point("b1", "stops", 11.352), Point("s1", "stations"));

        var layers = await MergedAsync($"{first},{second}", query: "&operationmode=pointsandtracks&enableclustering=false");

        Assert.Equal(new[] { "shapes", "stations", "stops" }, layers.Keys.Order());
        var stops = layers["stops"].ToDictionary(f => (string)f["id"]!, f => (string)f["key"]!);
        Assert.Equal(new Dictionary<string, string> { ["a1"] = first, ["a2"] = first, ["b1"] = second }, stops);
        Assert.Equal(second, Assert.Single(layers["stations"])["key"]);
        var shape = Assert.Single(layers["shapes"]);
        Assert.Equal(first, shape["key"]);
        Assert.Equal("track", shape["geom_type"]);
    }

    [Fact]
    public async Task PointsClusterAcrossKeysAtLowZoom()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, Point("a1", "stops"));
        await LoadAsync(second, Point("b1", "stops", 11.3501));

        var cluster = Assert.Single((await MergedAsync($"{second},{first}", LowTile))["stops"]);

        Assert.Equal(2L, Convert.ToInt64(cluster["count"]));
        Assert.Equal(true, cluster["cluster"]);
        Assert.Equal(string.Join(",", new[] { first, second }.Order(StringComparer.Ordinal)), cluster["key"]);
        var members = JsonDocument.Parse((string)cluster["members"]!).RootElement.EnumerateArray()
            .ToDictionary(m => m.GetProperty("id").GetString()!, m => m.GetProperty("key").GetString()!);
        Assert.Equal(new Dictionary<string, string> { ["a1"] = first, ["b1"] = second }, members);

        var single = Assert.Single((await MergedAsync(first, LowTile))["stops"]);
        Assert.Equal(first, single["key"]);
    }

    [Fact]
    public async Task SelectorAppliesToTheFeaturesAndClusterMembersOfEveryKey()
    {
        var first = Key();
        var second = Key();
        await LoadAsync(first, Point("a1", "stops"));
        await LoadAsync(second, Point("bb2", "stops", 11.3501));
        const string selector = "&jsonselector=route_id,nested.value";

        var features = (await MergedAsync($"{first},{second}", query: selector + "&enableclustering=false"))["stops"]
            .ToDictionary(f => (string)f["key"]!, f => JsonDocument.Parse((string)f["data"]!).RootElement);
        Assert.Equal("R-a1", features[first].GetProperty("route_id").GetString());
        Assert.Equal(2, features[first].GetProperty("nested.value").GetInt32());
        Assert.Equal("R-bb2", features[second].GetProperty("route_id").GetString());
        Assert.Equal(3, features[second].GetProperty("nested.value").GetInt32());

        var cluster = Assert.Single((await MergedAsync($"{first},{second}", LowTile, selector))["stops"]);
        var members = JsonDocument.Parse((string)cluster["members"]!).RootElement.EnumerateArray()
            .ToDictionary(m => m.GetProperty("key").GetString()!, m => m.GetProperty("data").GetProperty("route_id").GetString());
        Assert.Equal(new Dictionary<string, string?> { [first] = "R-a1", [second] = "R-bb2" }, members);
    }

    [Fact]
    public async Task UnknownAndNotYetLoadedKeysAreSkipped()
    {
        var known = Key();
        var loading = Key();
        await LoadAsync(known, Point("a1", "stops"));
        var store = factory.Services.GetRequiredService<LayerStore>();
        var request = Guid.NewGuid();
        await store.BeginAsync(loading, "v1", request, [], default);
        Assert.True(await store.AppendAsync(loading, "v1", request, await ParseAsync(Point("partial", "stops")), default));

        var layers = await MergedAsync($"{Key()},{loading},{known},{known}");

        var feature = Assert.Single(Assert.Single(layers).Value);
        Assert.Equal("a1", feature["id"]);
        Assert.Equal(known, feature["key"]);
    }

    [Fact]
    public async Task NoKeyWithFeaturesInTheTileIsNoContent()
    {
        var known = Key();
        await LoadAsync(known, Point("a1", "stops"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"/api/tiles/layers/{HighTile}.pbf?keys={Key()},{Key()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"/api/tiles/layers/14/0/0.pbf?keys={known}")).StatusCode);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("?keys=", "")]
    [InlineData("?keys=Bad_key", "")]
    [InlineData("?keys=a,,b", "")]
    [InlineData("?keys=,a", "")]
    [InlineData("?keys=a,", "")]
    [InlineData("?keys=a%20b", "")]
    [InlineData("?keys=too-many", "")]
    [InlineData("?keys=a", "25/0/0")]
    [InlineData("?keys=a", "2/4/0")]
    [InlineData("?keys=a", "2/0/-1")]
    [InlineData("?keys=a&operationmode=99", "")]
    [InlineData("?keys=a&operationmode=lines", "")]
    [InlineData("?keys=a&displaytracksonzoomlevel=23", "")]
    [InlineData("?keys=a&enableclustering=maybe", "")]
    [InlineData("?keys=a&jsonselector=name'--", "")]
    [InlineData("?keys=a&jsonselector=name,,id", "")]
    public async Task InvalidKeysOrTileParametersAreProblems(string query, string tile)
    {
        if (query == "?keys=too-many")
            query = "?keys=" + string.Join(",", Enumerable.Range(0, LayerKey.MaxListLength + 1).Select(i => $"k{i}"));
        using var response = await factory.CreateClient().GetAsync($"/api/tiles/layers/{(tile == "" ? "0/0/0" : tile)}.pbf{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task HundredKeysAndZoomTwentyFourAreAccepted()
    {
        var keys = string.Join(",", Enumerable.Range(0, LayerKey.MaxListLength).Select(i => $"absent-{i}"));
        using var response = await factory.CreateClient().GetAsync($"/api/tiles/layers/24/0/0.pbf?keys={keys}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Theory]
    [InlineData(HighTile, "")]
    [InlineData(HighTile, "&enableclustering=false")]
    [InlineData(HighTile, "&operationmode=pointsandtracks")]
    [InlineData(HighTile, "&operationmode=tracks")]
    [InlineData(LowTile, "")]
    [InlineData(LowTile, "&operationmode=pointsandtracks&displaytracksonzoomlevel=8")]
    [InlineData(HighTile, "&jsonselector=route_id,nested.value")]
    [InlineData(HighTile, "&jsonselector=route_id&enableclustering=false&operationmode=pointsandtracks")]
    [InlineData(LowTile, "&jsonselector=route_id,nested.value")]
    public async Task SingleKeyMatchesTheSingleKeyEndpointPlusKey(string tile, string query)
    {
        var key = Key();
        await LoadAsync(key, Point("a1", "stops"), Point("a2", "stops", 11.3501), Point("far", "stops", 11.4),
            Point("s1", "stations", 11.351), Line("shape", "shapes"));

        var expected = await SingleAsync(key, tile, query);
        var actual = await MergedAsync(key, tile, query);

        Assert.NotEmpty(expected);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (layer, features) in expected)
        {
            Assert.All(actual[layer], f => Assert.Equal(key, f["key"]));
            Assert.All(actual[layer], f => Assert.Equal(
                f.GetValueOrDefault("count") is > 1L ? JsonSerializer.Serialize(new Dictionary<string, object?> { [key] = f["count"] }) : null,
                f.GetValueOrDefault("counts")));
            Assert.Equal(Normalize(features), Normalize(actual[layer].Select(f => Without(Without(f, "key"), "counts"))));
        }
    }

    [Fact]
    public async Task SwaggerDocumentsTheMergedTileOperation()
    {
        var document = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var operation = document.GetProperty("paths").GetProperty("/api/tiles/layers/{z}/{x}/{y}.pbf").GetProperty("get");

        Assert.Equal("Get one MVT merging several layer keys", operation.GetProperty("summary").GetString());
        var keys = operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "keys");
        Assert.True(keys.GetProperty("required").GetBoolean());
        Assert.Equal(LayerKey.ListPattern, keys.GetProperty("schema").GetProperty("pattern").GetString());
        Assert.Contains(operation.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "jsonselector");
        Assert.True(operation.GetProperty("responses").GetProperty("200").GetProperty("content")
            .TryGetProperty("application/vnd.mapbox-vector-tile", out _));
        Assert.True(operation.GetProperty("responses").TryGetProperty("204", out _));
        Assert.True(operation.GetProperty("responses").TryGetProperty("400", out _));
    }

    private static Dictionary<string, object?> Without(Dictionary<string, object?> feature, string property) =>
        feature.Where(p => p.Key != property).ToDictionary(p => p.Key, p => p.Value);

    // Members are JSON text whose objects gain a key in the merged tile; compare them without it.
    private static List<string> Normalize(IEnumerable<Dictionary<string, object?>> features) => features
        .Select(f => string.Join("|", f.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key}={(p.Key == "members" && p.Value is string members ? StripMemberKeys(members) : p.Value)}")))
        .Order(StringComparer.Ordinal)
        .ToList();

    private static string StripMemberKeys(string members) => JsonSerializer.Serialize(
        JsonDocument.Parse(members).RootElement.EnumerateArray().Select(m => new
        {
            id = m.GetProperty("id").GetString(),
            data = m.GetProperty("data").ToString()
        }));
}
