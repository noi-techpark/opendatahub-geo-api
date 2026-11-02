// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerIntegrationTests(PostgisApiFactory factory)
{
    private HttpClient Client(bool authorized = true)
    {
        var client = factory.CreateClient();
        if (authorized)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PostgisApiFactory.Token);
        return client;
    }

    private static string Key() => "test." + Guid.NewGuid().ToString("N");

    private static string Point(string id, string layer = "stops") => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer, name = id, route_id = "R1", nested = new { value = 42 } },
        geometry = new { type = "Point", coordinates = new[] { 11.35, 46.5 } }
    });

    private async Task<LayerStatus> WaitAsync(HttpClient client, string key, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var status = await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{key}", timeout.Token);
            if (status!.Status == expected)
                return status;
            if (status.Status == "failed" && expected != "failed")
                Assert.Fail(status.Error);
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<LayerStatus> IngestAsync(HttpClient client, string key, string source, string version)
    {
        using var response = await client.PostAsJsonAsync($"/api/layers/{key}", new { source, version });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.EndsWith($"/api/layers/{key}", response.Headers.Location?.ToString());
        var status = (await response.Content.ReadFromJsonAsync<LayerStatus>())!;
        Assert.Equal("loading", status.Status);
        return status;
    }

    private static async Task<byte[]> TileAsync(HttpClient client, string key, string query = "")
    {
        using var response = await client.GetAsync($"/api/tiles/layer/{key}/14/8708/5795.pbf{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsByteArrayAsync();
    }

    [Fact]
    public async Task IngestServesMultipleLayersAndUsesSharedGeometryPipeline()
    {
        using var client = Client();
        var key = Key();
        var line = """
            {"type":"Feature","id":"shape-1","properties":{"layer":"shapes","name":"Route"},"geometry":{"type":"LineString","coordinates":[[11.34,46.5],[11.36,46.5]]}}
            """;
        var polygon = """
            {"type":"Feature","id":"area-1","properties":{"layer":"areas"},"geometry":{"type":"Polygon","coordinates":[[[11.348,46.499],[11.352,46.499],[11.352,46.501],[11.348,46.501],[11.348,46.499]]]}}
            """;
        await IngestAsync(client, key, factory.Source("\u001e" + string.Join("\n", Point("one"), Point("two"),
            Point("other", "stations"), line, polygon)), "v1");
        var status = await WaitAsync(client, key, "ready");
        Assert.Equal("v1", status.Version);
        Assert.Equal(5, status.FeatureCount);
        Assert.Equal(new[] { "areas", "shapes", "stations", "stops" }, status.Layers);
        Assert.Equal(new[] { 11.34, 46.499, 11.36, 46.501 }, status.Bounds);
        Assert.Null(status.Error);

        var layers = MvtReader.ReadLayers(await TileAsync(client, key, "?operationmode=pointsandtracks&jsonselector=route_id,nested.value"));
        Assert.Equal(status.Layers, layers.Keys.Order());
        var cluster = Assert.Single(layers["stops"]);
        Assert.Equal(2, Convert.ToInt64(cluster["count"]));
        Assert.Equal(true, cluster["cluster"]);
        var members = JsonDocument.Parse((string)cluster["members"]!).RootElement;
        Assert.Equal("R1", members[0].GetProperty("data").GetProperty("route_id").GetString());
        Assert.Equal(42, members[0].GetProperty("data").GetProperty("nested.value").GetInt32());
        Assert.Equal(false, Assert.Single(layers["stations"])["cluster"]);
        Assert.Equal("track", Assert.Single(layers["shapes"])["geom_type"]);
        Assert.Equal("track", Assert.Single(layers["areas"])["geom_type"]);

        var points = MvtReader.ReadLayers(await TileAsync(client, key, "?enableclustering=false"));
        Assert.Equal(new[] { "stations", "stops" }, points.Keys.Order());
        Assert.Equal(2, points["stops"].Count);
        Assert.All(points["stops"], f => Assert.Equal(false, f["cluster"]));
        var tracks = MvtReader.ReadLayers(await TileAsync(client, key, "?operationmode=tracks"));
        Assert.Equal(new[] { "areas", "shapes" }, tracks.Keys.Order());

        using var low = await client.GetAsync($"/api/tiles/layer/{key}/10/544/362.pbf?operationmode=pointsandtracks");
        Assert.Equal(new[] { "stations", "stops" }, MvtReader.ReadLayers(await low.Content.ReadAsByteArrayAsync()).Keys.Order());
        using var lowTracks = await client.GetAsync($"/api/tiles/layer/{key}/10/544/362.pbf?operationmode=tracks");
        Assert.Contains("shapes", MvtReader.ReadLayers(await lowTracks.Content.ReadAsByteArrayAsync()).Keys);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"/api/tiles/layer/{key}/14/0/0.pbf")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/layers/{key}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/layers/{key}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"/api/tiles/layer/{key}/0/0/0.pbf")).StatusCode);
        Assert.Equal(0, await FeatureCountAsync(key));
    }

    [Fact]
    public async Task VersionSwapRetainsOldDataRejectsStaleRequestsAndSupportsSameVersion()
    {
        using var client = Client();
        var store = factory.Services.GetRequiredService<LayerStore>();
        var key = Key();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var winner = Guid.NewGuid();
        var features = await ParseAsync(Point("old"));
        await store.BeginAsync(key, "same-version", first, default);
        Assert.True(await store.AppendAsync(key, "same-version", first, features, default));
        Assert.True(await store.PublishAsync(key, first, default));
        await store.BeginAsync(key, "failed-version", second, default);
        Assert.True(await store.AppendAsync(key, "failed-version", second, await ParseAsync(Point("partial")), default));
        Assert.Equal("old", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
        await store.FailAsync(key, second, "fixture failure", default);
        Assert.Equal("failed", (await store.GetAsync(key, default))!.Status);
        Assert.Equal("old", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
        await store.BeginAsync(key, "same-version", winner, default);
        Assert.False(await store.AppendAsync(key, "obsolete", second, features, default));
        Assert.False(await store.PublishAsync(key, second, default));
        Assert.True(await store.AppendAsync(key, "same-version", winner, await ParseAsync(Point("new")), default));
        Assert.True(await store.PublishAsync(key, winner, default));
        await store.FailAsync(key, second, "stale failure", default);
        var status = await store.GetAsync(key, default);
        Assert.Equal("ready", status!.Status);
        Assert.Equal("same-version", status.Version);
        Assert.Equal("new", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
        Assert.Equal(1, await FeatureCountAsync(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacingOrDeletingStreamingLoadCancelsItAndPreventsResurrection(bool delete)
    {
        using var client = Client();
        var key = Key();
        await IngestAsync(client, key, factory.Source(Point("old")), "v1");
        await WaitAsync(client, key, "ready");
        using var stream = new PausedStream(string.Join("\n", Enumerable.Range(0, 300).Select(i => Point($"partial-{i}"))) + "\n");
        var path = "/" + Guid.NewGuid().ToString("N");
        factory.Sources[path] = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        await IngestAsync(client, key, "http://source.test" + path, "v2");
        await stream.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(await FeatureCountAsync(key) >= 257);
        Assert.Equal("old", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
        if (delete)
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/layers/{key}")).StatusCode);
        else
        {
            await IngestAsync(client, key, factory.Source(Point("winner")), "v3");
            Assert.Equal("v3", (await WaitAsync(client, key, "ready")).Version);
        }
        await stream.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (delete)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/layers/{key}")).StatusCode);
            Assert.Equal(0, await FeatureCountAsync(key));
        }
        else
        {
            Assert.Equal("winner", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
            Assert.Equal(1, await FeatureCountAsync(key));
        }
    }

    [Fact]
    public async Task MalformedSequenceRemovesAlreadyWrittenBatchesAndPreservesActiveVersion()
    {
        using var client = Client();
        var key = Key();
        await IngestAsync(client, key, factory.Source(Point("old")), "v1");
        await WaitAsync(client, key, "ready");
        var source = string.Join("\n", Enumerable.Range(0, 300).Select(i => Point($"partial-{i}"))) + "\nnot-json";
        await IngestAsync(client, key, factory.Source(source), "v2");
        var failed = await WaitAsync(client, key, "failed");
        Assert.Contains("line 301", failed.Error);
        Assert.Equal(1, failed.FeatureCount);
        Assert.Equal(1, await FeatureCountAsync(key));
        Assert.Equal("old", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
    }

    [Fact]
    public async Task SuccessfulLoadPublishesEveryBatchAndIsolatesKeys()
    {
        using var client = Client();
        var key = Key();
        var other = Key();
        var source = string.Join("\n", Enumerable.Range(0, 600).Select(i => Point($"feature-{i}")));
        await IngestAsync(client, key, factory.Source(source), "large");
        Assert.Equal(600, (await WaitAsync(client, key, "ready")).FeatureCount);
        Assert.Equal(600, await FeatureCountAsync(key));
        await IngestAsync(client, other, factory.Source(Point("separate")), "other");
        await WaitAsync(client, other, "ready");
        Assert.Equal("separate", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, other)))["id"]);
        var features = MvtReader.ReadFeatures(await TileAsync(client, key, "?enableclustering=false"));
        Assert.Equal(600, features.Count);
        Assert.DoesNotContain(features, f => (string?)f["id"] == "separate");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateIdsOrUnparseableGeometryFailWithoutPublishing(bool duplicate)
    {
        using var client = Client();
        var key = Key();
        var source = duplicate ? Point("same") + "\n" + Point("same") :
            """{"type":"Feature","id":1,"properties":{"layer":"stops"},"geometry":{"type":"NoSuchGeometry","coordinates":[]}}""";
        await IngestAsync(client, key, factory.Source(source), "bad");
        Assert.NotNull((await WaitAsync(client, key, "failed")).Error);
        Assert.Equal(0, await FeatureCountAsync(key));
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"/api/tiles/layer/{key}/0/0/0.pbf")).StatusCode);
    }

    [Fact]
    public async Task EmptyAndFailedDownloadsHaveExplicitStatus()
    {
        using var client = Client();
        var key = Key();
        await IngestAsync(client, key, factory.Source(""), "empty");
        var status = await WaitAsync(client, key, "ready");
        Assert.Equal(0, status.FeatureCount);
        Assert.Null(status.Bounds);
        Assert.Empty(status.Layers);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync($"/api/tiles/layer/{key}/0/0/0.pbf")).StatusCode);
        await IngestAsync(client, key, "http://source.test/missing", "failed");
        Assert.Equal("Source download failed.", (await WaitAsync(client, key, "failed")).Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-token")]
    public async Task WritesRequireBearerToken(string? token)
    {
        using var client = Client(false);
        if (token != null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var key = Key();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"/api/layers/{key}", new { source = "http://source.test/a", version = "v1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync($"/api/layers/{key}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/layers/{key}")).StatusCode);
    }

    [Theory]
    [InlineData("http://source.test/a", "")]
    [InlineData("file:///tmp/a", "v1")]
    [InlineData("not-a-url", "v1")]
    public async Task InvalidRequestIsRejected(string source, string version)
    {
        using var client = Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/layers/{Key()}", new { source, version })).StatusCode);
    }

    [Theory]
    [InlineData("/api/layers/Bad_key")]
    [InlineData("/api/tiles/layer/Bad_key/0/0/0.pbf")]
    [InlineData("/api/tiles/layer/good/23/0/0.pbf")]
    [InlineData("/api/tiles/layer/good/2/4/0.pbf")]
    [InlineData("/api/tiles/layer/good/2/0/-1.pbf")]
    [InlineData("/api/tiles/layer/good/0/0/0.pbf?operationmode=99")]
    [InlineData("/api/tiles/layer/good/0/0/0.pbf?displaytracksonzoomlevel=-1")]
    [InlineData("/api/tiles/layer/good/0/0/0.pbf?jsonselector=name'--")]
    public async Task InvalidPathsAndTileParametersAreRejected(string path)
    {
        using var client = Client(false);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task StartupRecoveryKeepsActiveVersionAndCleansInterruptedLoad()
    {
        using var client = Client();
        var store = factory.Services.GetRequiredService<LayerStore>();
        var key = Key();
        var ready = Guid.NewGuid();
        var interrupted = Guid.NewGuid();
        await store.BeginAsync(key, "ready", ready, default);
        await store.AppendAsync(key, "ready", ready, await ParseAsync(Point("old")), default);
        await store.PublishAsync(key, ready, default);
        await store.BeginAsync(key, "interrupted", interrupted, default);
        await store.AppendAsync(key, "interrupted", interrupted, await ParseAsync(Point("partial")), default);
        await store.InitializeAsync(default);
        var status = await store.GetAsync(key, default);
        Assert.Equal("failed", status!.Status);
        Assert.Contains("restart", status.Error);
        Assert.Equal(1, await FeatureCountAsync(key));
        Assert.Equal("old", Assert.Single(MvtReader.ReadFeatures(await TileAsync(client, key)))["id"]);
    }

    private async Task<long> FeatureCountAsync(string key)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM layer_feature WHERE key = @key", connection);
        command.Parameters.AddWithValue("key", key);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<LayerFeature>> ParseAsync(string sequence)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sequence));
        var features = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream))
            features.Add(feature);
        return features;
    }

    private sealed class PausedStream(string initial) : Stream
    {
        private readonly byte[] _initial = Encoding.UTF8.GetBytes(initial);
        private int _offset;
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _initial.Length)
            {
                var size = Math.Min(buffer.Length, _initial.Length - _offset);
                _initial.AsMemory(_offset, size).CopyTo(buffer);
                _offset += size;
                return size;
            }
            Paused.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { Cancelled.TrySetResult(); }
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
