// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

/// <summary>Several instances on one database, and the bounds and configuration of one instance.</summary>
[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerReplicaIntegrationTests(PostgisApiFactory factory)
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    private static string Key() => "replica." + Guid.NewGuid().ToString("N");

    private static string Point(string id) => JsonSerializer.Serialize(new
    {
        type = "Feature", id, properties = new { layer = "stops", name = id },
        geometry = new { type = "Point", coordinates = new[] { 11.35, 46.5 } }
    });

    private static async Task<List<LayerFeature>> ParseAsync(params string[] features)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", features)));
        var parsed = new List<LayerFeature>();
        await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream))
            parsed.Add(feature);
        return parsed;
    }

    /// <summary>The repository of another instance: same database, its own loader name.</summary>
    private LayerRepository OtherInstance() => new(factory.Services.GetRequiredService<NpgsqlDataSource>(),
        factory.Services.GetRequiredService<LayerFilterStore>());

    private async Task ReadyAsync(LayerRepository layers, string key, string id)
    {
        var request = Guid.NewGuid();
        await layers.BeginAsync(key, "ready", request, [], default);
        Assert.True(await layers.AppendAsync(key, "ready", request, await ParseAsync(Point(id)), default));
        Assert.True(await layers.PublishAsync(key, request, default));
    }

    private async Task<long> ExecuteAsync(string sql, string key)
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("key", key);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task<long> FeatureCountAsync(string key) =>
        ExecuteAsync("SELECT count(*) FROM layer_feature WHERE key = @key", key);

    private Task StopRenewingAsync(string key) =>
        ExecuteAsync("UPDATE layer SET heartbeat_at = now() - interval '1 hour' WHERE key = @key", key);

    private async Task<string[]> TileIdsAsync(string key)
    {
        using var response = await factory.CreateClient().GetAsync($"/api/tiles/layer/{key}/14/8708/5795.pbf?enableclustering=false");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return MvtReader.ReadFeatures(await response.Content.ReadAsByteArrayAsync()).Select(f => (string)f["id"]!).Order().ToArray();
    }

    [Fact]
    public async Task CleaningLeavesTheRunningLoadOfAnotherInstanceAlone()
    {
        var key = Key();
        var mine = factory.Layers;
        var other = OtherInstance();
        await ReadyAsync(mine, key, "old");
        var request = Guid.NewGuid();
        await other.BeginAsync(key, "v2", request, [], default);
        Assert.True(await other.AppendAsync(key, "v2", request, await ParseAsync(Point("new-1")), default));

        Assert.DoesNotContain(key, await mine.FailStaleLoadsAsync(StaleAfter, default));
        await mine.DeleteOrphanedFeaturesAsync(default);

        Assert.Equal(2, await FeatureCountAsync(key));
        Assert.True(await other.AppendAsync(key, "v2", request, await ParseAsync(Point("new-2")), default));
        Assert.True(await other.PublishAsync(key, request, default));
        Assert.Equal(["new-1", "new-2"], await TileIdsAsync(key));
    }

    [Fact]
    public async Task ALoadThatNobodyRenewsIsFailedAndCanNoLongerWriteOrPublish()
    {
        var key = Key();
        var other = OtherInstance();
        await ReadyAsync(factory.Layers, key, "old");
        var request = Guid.NewGuid();
        await other.BeginAsync(key, "v2", request, [], default);
        Assert.True(await other.AppendAsync(key, "v2", request, await ParseAsync(Point("partial")), default));
        await StopRenewingAsync(key);

        Assert.Contains(key, await factory.Layers.FailStaleLoadsAsync(StaleAfter, default));

        var status = await factory.Layers.GetAsync(key, default);
        Assert.Equal(LayerState.failed, status!.Status);
        Assert.Contains("stopped", status.Error);
        Assert.Equal(1, await FeatureCountAsync(key));
        Assert.False(await other.AppendAsync(key, "v2", request, await ParseAsync(Point("late")), default));
        Assert.False(await other.PublishAsync(key, request, default));
        Assert.Equal(["old"], await TileIdsAsync(key));
    }

    [Fact]
    public async Task RenewingKeepsTheLoadsOfAnInstanceAliveEvenBeforeTheirFirstBatch()
    {
        var key = Key();
        var other = OtherInstance();
        var request = Guid.NewGuid();
        await other.BeginAsync(key, "v1", request, [], default);
        await StopRenewingAsync(key);

        await other.RenewAsync(default);

        Assert.DoesNotContain(key, await factory.Layers.FailStaleLoadsAsync(StaleAfter, default));
        Assert.Equal(LayerState.loading, (await factory.Layers.GetAsync(key, default))!.Status);
        Assert.True(await other.AppendAsync(key, "v1", request, await ParseAsync(Point("a")), default));
    }

    [Fact]
    public async Task OrphanedFeaturesAreRemovedAndTheActiveAndLoadingVersionsKept()
    {
        var key = Key();
        var other = OtherInstance();
        await ReadyAsync(factory.Layers, key, "old");
        var superseded = Guid.NewGuid();
        await other.BeginAsync(key, "v2", superseded, [], default);
        Assert.True(await other.AppendAsync(key, "v2", superseded, await ParseAsync(Point("superseded")), default));
        var loading = Guid.NewGuid();
        await factory.Layers.BeginAsync(key, "v3", loading, [], default);
        Assert.True(await factory.Layers.AppendAsync(key, "v3", loading, await ParseAsync(Point("loading")), default));

        await factory.Layers.DeleteOrphanedFeaturesAsync(default);

        Assert.Equal(2, await FeatureCountAsync(key));
        Assert.True(await factory.Layers.PublishAsync(key, loading, default));
        Assert.Equal(["loading"], await TileIdsAsync(key));
    }

    private WebApplicationFactory<Program> WithSettings(Dictionary<string, string?> settings) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(settings)));

    [Fact]
    public async Task AnIngestBeyondTheLoadsOfAnInstanceWaitsBeforeItsBodyIsRead()
    {
        var spoolDirectory = Path.Combine(Path.GetTempPath(), "geo-test-limited-" + Guid.NewGuid().ToString("N"));
        await using var limited = WithSettings(new()
        {
            ["GEO_INGEST_MAX_LOADS"] = "1",
            ["GEO_INGEST_MAX_QUEUED"] = "0",
            ["GEO_INGEST_SPOOL_DIR"] = spoolDirectory
        });
        using var client = limited.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PostgisApiFactory.Token);
        var ingest = limited.Services.GetRequiredService<LayerIngestService>();
        var first = Key();
        var second = Key();
        HeldAtEndStream? held = null;
        factory.WrapNextSpool(spool => held = new HeldAtEndStream(spool));

        using (var accepted = await client.PostAsync($"/api/layers/{first}?version=v1", Body(Point("a"))))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await TestWait.UntilAsync(() => held != null, "the first load to open its spool");
        await held!.Held.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var waiting = client.PostAsync($"/api/layers/{second}?version=v1", Body(Point("b")));
        await TestWait.UntilAsync(() => ingest.WaitingForAdmission == 1, "the second ingest to wait for admission");

        Assert.False(waiting.IsCompleted);
        Assert.Single(Directory.GetFiles(spoolDirectory, "*.geojsonseq"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/layers/{second}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/layers/{first}")).StatusCode);
        using var response = await waiting;
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await TestWait.UntilAsync(async () =>
            (await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{second}"))!.Status == LayerState.ready, "the second load");
    }

    private static HttpContent Body(string sequence) => new StringContent(sequence, Encoding.UTF8, "application/geo+json-seq");

    [Fact]
    public async Task TwoInstancesCleaningAtOnceFailEachStaleLoadOnce()
    {
        var keys = Enumerable.Range(0, 6).Select(_ => Key()).ToArray();
        var dead = OtherInstance();
        foreach (var key in keys)
        {
            var request = Guid.NewGuid();
            await dead.BeginAsync(key, "v1", request, [], default);
            Assert.True(await dead.AppendAsync(key, "v1", request, await ParseAsync(Point("a"), Point("b")), default));
            await StopRenewingAsync(key);
        }
        var first = OtherInstance();
        var second = OtherInstance();

        var cleaned = await Task.WhenAll(
            Task.Run(async () => { var failed = await first.FailStaleLoadsAsync(StaleAfter, default); await first.DeleteOrphanedFeaturesAsync(default); return failed; }),
            Task.Run(async () => { var failed = await second.FailStaleLoadsAsync(StaleAfter, default); await second.DeleteOrphanedFeaturesAsync(default); return failed; }));

        var failedKeys = cleaned.SelectMany(k => k).Where(keys.Contains).ToList();
        Assert.Equal(keys.Order(), failedKeys.Order());
        foreach (var key in keys)
        {
            Assert.Equal(LayerState.failed, (await factory.Layers.GetAsync(key, default))!.Status);
            Assert.Equal(0, await FeatureCountAsync(key));
        }
    }

    [Fact]
    public async Task ALoadSupersededByAnotherInstanceStopsAndLeavesTheNewOneAlone()
    {
        var key = Key();
        var first = OtherInstance();
        var second = OtherInstance();
        var superseded = Guid.NewGuid();
        await first.BeginAsync(key, "v1", superseded, [], default);
        Assert.True(await first.AppendAsync(key, "v1", superseded, await ParseAsync(Point("old-1")), default));

        var winner = Guid.NewGuid();
        await second.BeginAsync(key, "v2", winner, [], default);
        Assert.False(await first.AppendAsync(key, "v1", superseded, await ParseAsync(Point("old-2")), default));
        Assert.False(await first.PublishAsync(key, superseded, default));
        await first.FailAsync(key, superseded, "superseded", default);

        var status = await factory.Layers.GetAsync(key, default);
        Assert.Equal((LayerState.loading, "v2"), (status!.Status, status.Version));
        Assert.True(await second.AppendAsync(key, "v2", winner, await ParseAsync(Point("new")), default));
        Assert.True(await second.PublishAsync(key, winner, default));
        Assert.Equal(["new"], await TileIdsAsync(key));
        Assert.Equal(1, await FeatureCountAsync(key));
    }

    [Fact]
    public async Task TheFeaturesOfASupersededLoadWhoseInstanceDiedAreCleaned()
    {
        var key = Key();
        var dead = OtherInstance();
        await ReadyAsync(factory.Layers, key, "old");
        var superseded = Guid.NewGuid();
        await dead.BeginAsync(key, "v2", superseded, [], default);
        Assert.True(await dead.AppendAsync(key, "v2", superseded, await ParseAsync(Point("orphan")), default));
        var failing = Guid.NewGuid();
        await factory.Layers.BeginAsync(key, "v3", failing, [], default);
        await factory.Layers.FailAsync(key, failing, "fixture failure", default);
        Assert.Equal(2, await FeatureCountAsync(key));

        await factory.Layers.DeleteOrphanedFeaturesAsync(default);

        Assert.Equal(1, await FeatureCountAsync(key));
        Assert.Equal(["old"], await TileIdsAsync(key));
    }

    [Fact]
    public async Task ALineOverTheLimitFailsTheLoadWithItsReason()
    {
        await using var strict = WithSettings(new()
        {
            ["GEO_INGEST_MAX_LINE_BYTES"] = "300",
            ["GEO_INGEST_SPOOL_DIR"] = Path.Combine(Path.GetTempPath(), "geo-test-strict-" + Guid.NewGuid().ToString("N"))
        });
        using var client = strict.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PostgisApiFactory.Token);
        var key = Key();
        var large = Point("large").Replace("\"large\"}", "\"" + new string('x', 400) + "\"}");

        using (var response = await client.PostAsync($"/api/layers/{key}?version=v1", Body(Point("a") + "\n" + large)))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        LayerStatus? status = null;
        await TestWait.UntilAsync(async () =>
            (status = await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{key}"))!.Status == LayerState.failed, "the load to fail");
        Assert.Contains("Line 2 is longer than 300 bytes", status!.Error);
        Assert.Equal(0, await FeatureCountAsync(key));
    }

    [Fact]
    public void AMissingIngestTokenStopsTheStartWhileIngestIsEnabled()
    {
        using var noToken = WithSettings(new() { ["GEO_INGEST_TOKEN"] = "" });
        var error = Assert.ThrowsAny<Exception>(() => noToken.CreateClient());
        Assert.Contains("GEO_INGEST_TOKEN", error.ToString());
    }

    [Fact]
    public async Task WithIngestDisabledNoTokenIsNeededAndTheWriteRoutesAreNotServed()
    {
        await using var disabled = WithSettings(new() { ["GEO_INGEST_TOKEN"] = "", ["GEO_INGEST_ENABLED"] = "false" });
        using var client = disabled.CreateClient();

        using var post = await client.PostAsync($"/api/layers/{Key()}?version=v1", Body(Point("a")));
        using var delete = await client.DeleteAsync($"/api/layers/{Key()}");

        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Equal("application/problem+json", post.Content.Headers.ContentType?.MediaType);
        Assert.Contains("GEO_INGEST_ENABLED", await post.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
    }
}
