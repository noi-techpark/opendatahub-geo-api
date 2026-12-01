// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenDataHubVectorTileApi.Models;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerSetFilterIntegrationTests(PostgisApiFactory factory)
{
    private const string HighTile = "14/8708/5795";
    private const string LowTile = "10/544/362";

    private static string Key() => "set." + Guid.NewGuid().ToString("N");

    private static string Poi(string id, object? tags, double lon = 11.35, string origin = "lts", string layer = "points") =>
        JsonSerializer.Serialize(new
        {
            type = "Feature", id, properties = new { layer, title = id, origin, tags },
            geometry = new { type = "Point", coordinates = new[] { lon, 46.5 } }
        });

    private HttpClient Client()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PostgisApiFactory.Token);
        return client;
    }

    private async Task<LayerStatus> IngestAsync(string key, string filters, params string[] features)
    {
        using var client = Client();
        var content = new StringContent(string.Join("\n", features), Encoding.UTF8, "application/geo+json-seq");
        using var response = await client.PostAsync($"/api/layers/{key}?version=v1&filters={Uri.EscapeDataString(filters)}", content);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        LayerStatus? status = null;
        await TestWait.UntilAsync(async () =>
        {
            status = await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{key}");
            return status!.Status is LayerState.ready or LayerState.failed;
        }, $"{key} to finish loading");
        return status!;
    }

    private async Task<JsonElement> FiltersAsync(string path)
    {
        using var response = await factory.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("filters");
    }

    private async Task<HttpResponseMessage> TileAsync(string path, string filter) =>
        await factory.CreateClient().GetAsync(path + (path.Contains('?') ? "&" : "?") + "filter=" + Uri.EscapeDataString(filter));

    private async Task<string[]> IdsAsync(string path, string filter, string layer = "points")
    {
        using var response = await TileAsync(path, filter);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return [];
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var features = MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync())[layer];
        return features.Select(p => (string)p["id"]!).Order(StringComparer.Ordinal).ToArray();
    }

    private static object Values(JsonElement filter) => filter.GetProperty("values").EnumerateArray()
        .Select(v => (v.GetProperty("value").GetString(), v.GetProperty("count").GetInt64())).ToArray();

    [Fact]
    public async Task ASetIsCountedPerElement()
    {
        var key = Key();
        var status = await IngestAsync(key, "tags:set,origin:enum",
            Poi("a", new[] { "hiking", "summer" }), Poi("b", new[] { "hiking" }), Poi("c", new[] { "cycling", "summer" }),
            Poi("d", Array.Empty<string>()), Poi("e", null));
        Assert.Equal((LayerState.ready, null), (status.Status, status.Error));

        var filters = await FiltersAsync($"/api/tiles/layer/{key}/filters");

        var tags = filters.EnumerateArray().Single(f => f.GetProperty("name").GetString() == "tags");
        Assert.Equal("set", tags.GetProperty("type").GetString());
        Assert.Equal(new[] { ("hiking", 2L), ("summer", 2L), ("cycling", 1L) }, Values(tags));
        Assert.Equal(0, tags.GetProperty("other").GetInt64());
    }

    [Fact]
    public async Task ATileFilterKeepsTheFeaturesHoldingAnyOfItsValues()
    {
        var key = Key();
        await IngestAsync(key, "tags:set,origin:enum",
            Poi("a", new[] { "hiking", "summer" }), Poi("b", new[] { "hiking" }, 11.3501, "civis"),
            Poi("c", new[] { "cycling" }, 11.3502), Poi("d", null, 11.3503));
        var path = $"/api/tiles/layer/{key}/{HighTile}.pbf?enableclustering=false";

        Assert.Equal(new[] { "a", "b" }, await IdsAsync(path, "tags:hiking"));
        Assert.Equal(new[] { "a", "b", "c" }, await IdsAsync(path, "tags:hiking|cycling"));
        Assert.Equal(new[] { "a" }, await IdsAsync(path, "tags:hiking;origin:lts"));
        Assert.Empty(await IdsAsync(path, "tags:winter"));
    }

    [Fact]
    public async Task ASetMergesOnlyWithASet()
    {
        var first = Key();
        var second = Key();
        var scalar = Key();
        await IngestAsync(first, "tags:set", Poi("a", new[] { "hiking", "summer" }), Poi("b", new[] { "cycling" }, 11.3501));
        await IngestAsync(second, "tags:set", Poi("x", new[] { "hiking" }, 11.3502));
        await IngestAsync(scalar, "tags:enum", JsonSerializer.Serialize(new
        {
            type = "Feature", id = "s", properties = new { layer = "points", tags = "hiking" },
            geometry = new { type = "Point", coordinates = new[] { 11.3503, 46.5 } }
        }));

        var sets = await FiltersAsync($"/api/tiles/layers/filters?keys={first},{second}");
        var tags = Assert.Single(sets.EnumerateArray());
        Assert.Equal("set", tags.GetProperty("type").GetString());
        Assert.Equal(new[] { ("hiking", 2L), ("cycling", 1L), ("summer", 1L) }, Values(tags));
        Assert.Equal(new[] { "a", "x" },
            await IdsAsync($"/api/tiles/layers/{HighTile}.pbf?keys={first},{second}&enableclustering=false", "tags:hiking"));

        Assert.Equal(0, (await FiltersAsync($"/api/tiles/layers/filters?keys={first},{scalar}")).GetArrayLength());
        using var mixed = await TileAsync($"/api/tiles/layers/{HighTile}.pbf?keys={first},{scalar}", "tags:hiking");
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
    }

    [Theory]
    [InlineData(65, 1, "has 65 elements, at most 64")]
    [InlineData(1, 257, "has an element longer than 256 characters")]
    public async Task AFeatureBeyondTheLimitsFailsTheLoad(int elements, int length, string problem)
    {
        var key = Key();
        var tags = Enumerable.Range(0, elements).Select(i => $"t{i}".PadRight(length, 'x')).ToArray();
        var status = await IngestAsync(key, "tags:set", Poi("a", new[] { "hiking" }), Poi("b", tags, 11.3501));

        Assert.Equal(LayerState.failed, status.Status);
        Assert.Equal($"Feature b of layer points: tags, declared set, {problem}.", status.Error);
    }

    [Fact]
    public async Task ASetPropertyThatIsNotAnArrayOfStringsFailsTheLoad()
    {
        var key = Key();
        var status = await IngestAsync(key, "tags:set", Poi("a", "hiking"));

        Assert.Equal(LayerState.failed, status.Status);
        Assert.Equal("Feature a of layer points: tags, declared set, is not an array of strings.", status.Error);
    }

    [Fact]
    public async Task ARepeatedElementFailsTheLoad()
    {
        var key = Key();
        var status = await IngestAsync(key, "tags:set", Poi("a", new[] { "hiking", "summer", "hiking" }));

        Assert.Equal(LayerState.failed, status.Status);
        Assert.Equal("Feature a of layer points: tags, declared set, holds the element \"hiking\" twice.", status.Error);
    }

    [Fact]
    public async Task ASetFilterIsAppliedBeforeClustering()
    {
        var key = Key();
        await IngestAsync(key, "tags:set",
            Poi("a", new[] { "hiking" }), Poi("b", new[] { "cycling", "hiking" }, 11.3501), Poi("c", new[] { "cycling" }, 11.3502));
        var path = $"/api/tiles/layer/{key}/{LowTile}.pbf?jsonselector=title";

        using var response = await TileAsync(path, "tags:hiking");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cluster = Assert.Single(MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync())["points"]);
        Assert.Equal(2L, Convert.ToInt64(cluster["count"]));
        var members = JsonDocument.Parse((string)cluster["members"]!).RootElement.EnumerateArray().Select(m => m.GetProperty("id").GetString());
        Assert.Equal(new[] { "a", "b" }, members.Order());
    }

    [Fact]
    public async Task ASetOfOneLayerLeavesAScalarOfTheSameNameInAnotherAlone()
    {
        var key = Key();
        var status = await IngestAsync(key, "tags:set:points",
            Poi("a", new[] { "hiking" }), Poi("b", new[] { "cycling" }, 11.3501),
            Poi("s", "hiking", 11.3502, layer: "stations"), Poi("t", "other", 11.3503, layer: "stations"));
        Assert.Equal((LayerState.ready, null), (status.Status, status.Error));

        var tags = Assert.Single((await FiltersAsync($"/api/tiles/layer/{key}/filters")).EnumerateArray());
        Assert.Equal(new[] { ("cycling", 1L), ("hiking", 1L) }, Values(tags));

        var path = $"/api/tiles/layer/{key}/{HighTile}.pbf?enableclustering=false";
        Assert.Equal(new[] { "a" }, await IdsAsync(path, "tags:hiking"));
        Assert.Equal(new[] { "s", "t" }, await IdsAsync(path, "tags:hiking", "stations"));
    }
}
