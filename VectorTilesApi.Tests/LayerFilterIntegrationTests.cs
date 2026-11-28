// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

[Collection("PostGIS")]
[Trait("Category", "Integration")]
public class LayerFilterIntegrationTests(PostgisApiFactory factory)
{
    private const string HighTile = "14/8708/5795";
    private const string LowTile = "10/544/362";

    private static string Key() => "filter." + Guid.NewGuid().ToString("N");

    private static string Station(string id, string origin, bool active, double lon = 11.35, string layer = "stations") =>
        JsonSerializer.Serialize(new
        {
            type = "Feature", id, properties = new { layer, title = id, origin, active },
            geometry = new { type = "Point", coordinates = new[] { lon, 46.5 } }
        });

    private HttpClient Client()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PostgisApiFactory.Token);
        return client;
    }

    private async Task IngestAsync(string key, string filters, params string[] features)
    {
        using var client = Client();
        var content = new StringContent(string.Join("\n", features), Encoding.UTF8, "application/geo+json-seq");
        using var response = await client.PostAsync($"/api/layers/{key}?version=v1&filters={Uri.EscapeDataString(filters)}", content);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await TestWait.UntilAsync(async () =>
            (await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{key}"))!.Status == LayerState.ready, $"{key} to be ready");
    }

    private async Task<JsonElement> FiltersAsync(string path)
    {
        using var response = await factory.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("filters");
    }

    private async Task<HttpResponseMessage> TileAsync(string path, string filter) =>
        await factory.CreateClient().GetAsync(path + (path.Contains('?') ? "&" : "?") + "filter=" + Uri.EscapeDataString(filter));

    private static async Task<List<Dictionary<string, object?>>> LayerAsync(HttpResponseMessage response, string layer)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return MvtReader.ReadLayers(await response.Content.ReadAsByteArrayAsync())[layer];
    }

    private static object Values(JsonElement filter) => filter.GetProperty("values").EnumerateArray()
        .Select(v => (v.GetProperty("value").GetString(), v.GetProperty("count").GetInt64())).ToArray();

    [Fact]
    public async Task IngestCountsTheDeclaredAttributesOfTheVersion()
    {
        var key = Key();
        await IngestAsync(key, "active:bool,origin:enum:stations",
            Station("a", "A22", true), Station("b", "A22", false), Station("c", "B:2", true), Station("d", "C", true, layer: "other"));

        var filters = await FiltersAsync($"/api/tiles/layer/{key}/filters");

        Assert.Equal(2, filters.GetArrayLength());
        Assert.Equal("active", filters[0].GetProperty("name").GetString());
        Assert.Equal("bool", filters[0].GetProperty("type").GetString());
        Assert.Equal(new[] { ("true", 3L), ("false", 1L) }, Values(filters[0]));
        Assert.Equal("origin", filters[1].GetProperty("name").GetString());
        Assert.Equal(new[] { ("A22", 2L), ("B:2", 1L) }, Values(filters[1]));
        Assert.Equal(0, filters[1].GetProperty("other").GetInt64());
    }

    [Fact]
    public async Task ALayerWithoutADeclarationHasNoFilters()
    {
        var key = Key();
        var store = factory.Layers;
        var request = Guid.NewGuid();
        await store.BeginAsync(key, "v1", request, [], default);
        await store.PublishAsync(key, request, default);

        Assert.Equal(0, (await FiltersAsync($"/api/tiles/layer/{key}/filters")).GetArrayLength());
        using var tile = await TileAsync($"/api/tiles/layer/{key}/{HighTile}.pbf", "origin:A22");
        Assert.Equal(HttpStatusCode.BadRequest, tile.StatusCode);
        using var unknown = await factory.CreateClient().GetAsync($"/api/tiles/layer/{Key()}/filters");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task MalformedDeclarationIsRejectedBeforeTheBodyIsRead()
    {
        using var client = Client();
        var content = new StringContent(Station("a", "A22", true), Encoding.UTF8, "application/geo+json-seq");
        using var response = await client.PostAsync($"/api/layers/{Key()}?version=v1&filters=origin:text", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task FilterIsAppliedBeforeClustering()
    {
        var key = Key();
        await IngestAsync(key, "active:bool,origin:enum",
            Station("a", "A22", true), Station("b", "A22", false, 11.3501), Station("c", "B:2", true, 11.3502));
        var path = $"/api/tiles/layer/{key}/{LowTile}.pbf?jsonselector=title";

        var all = Assert.Single(await LayerAsync(await factory.CreateClient().GetAsync(path), "stations"));
        Assert.Equal(3L, Convert.ToInt64(all["count"]));

        var a22 = Assert.Single(await LayerAsync(await TileAsync(path, "origin:A22"), "stations"));
        Assert.Equal(2L, Convert.ToInt64(a22["count"]));
        var members = JsonDocument.Parse((string)a22["members"]!).RootElement.EnumerateArray().Select(m => m.GetProperty("id").GetString());
        Assert.Equal(new[] { "a", "b" }, members.Order());

        var escaped = Assert.Single(await LayerAsync(await TileAsync(path, @"origin:B\:2|A22;active:true"), "stations"));
        Assert.Equal(2L, Convert.ToInt64(escaped["count"]));

        var single = Assert.Single(await LayerAsync(await TileAsync(path, "active:false"), "stations"));
        Assert.Equal(1L, Convert.ToInt64(single["count"]));
        Assert.Equal("b", single["id"]);

        using var none = await TileAsync(path, "origin:nowhere");
        Assert.Equal(HttpStatusCode.NoContent, none.StatusCode);
    }

    [Theory]
    [InlineData("title:a")]
    [InlineData("active:yes")]
    [InlineData("origin:a;origin:b")]
    [InlineData(@"origin:a\b")]
    public async Task UndeclaredOrMalformedFiltersAreBadRequests(string filter)
    {
        var key = Key();
        await IngestAsync(key, "active:bool,origin:enum", Station("a", "A22", true));
        using var single = await TileAsync($"/api/tiles/layer/{key}/{HighTile}.pbf", filter);
        Assert.Equal(HttpStatusCode.BadRequest, single.StatusCode);
        using var merged = await TileAsync($"/api/tiles/layers/{HighTile}.pbf?keys={key}", filter);
        Assert.Equal(HttpStatusCode.BadRequest, merged.StatusCode);
    }

    [Fact]
    public async Task MergedFilterNarrowsOnlyTheLayersThatDeclareTheAttribute()
    {
        var stations = Key();
        var other = Key();
        await IngestAsync(stations, "origin:enum:stations",
            Station("a", "A22", true), Station("b", "B", true, 11.3501), Station("s", "B", true, 11.3502, "shapes"));
        await IngestAsync(other, "origin:enum", Station("x", "A22", true, 11.3503), Station("y", "C", true, 11.3504));
        var keys = string.Join(',', stations, other);

        var filters = await FiltersAsync($"/api/tiles/layers/filters?keys={keys},{Key()}");
        Assert.Equal(new[] { ("A22", 2L), ("B", 1L), ("C", 1L) }, Values(Assert.Single(filters.EnumerateArray())));

        var cluster = Assert.Single(await LayerAsync(await TileAsync($"/api/tiles/layers/{LowTile}.pbf?keys={keys}", "origin:A22"), "stations"));
        Assert.Equal(2L, Convert.ToInt64(cluster["count"]));
        var counts = JsonDocument.Parse((string)cluster["counts"]!).RootElement;
        Assert.Equal(1, counts.GetProperty(stations).GetInt32());
        Assert.Equal(1, counts.GetProperty(other).GetInt32());

        var shapes = await LayerAsync(await TileAsync($"/api/tiles/layers/{HighTile}.pbf?keys={keys}&enableclustering=false", "origin:A22"), "shapes");
        Assert.Equal("s", Assert.Single(shapes)["id"]);
    }

    [Fact]
    public async Task FilteredAndUnfilteredTilesAreCachedApart()
    {
        var key = Key();
        await IngestAsync(key, "origin:enum", Station("a", "A22", true), Station("b", "B", true, 11.3501));
        var path = $"/api/tiles/layer/{key}/{LowTile}.pbf";

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(2L, Convert.ToInt64(Assert.Single(await LayerAsync(await factory.CreateClient().GetAsync(path), "stations"))["count"]));
            Assert.Equal(1L, Convert.ToInt64(Assert.Single(await LayerAsync(await TileAsync(path, "origin:B"), "stations"))["count"]));
            Assert.Equal("a", Assert.Single(await LayerAsync(await TileAsync(path, "origin:A22"), "stations"))["id"]);
        }
    }

    [Fact]
    public async Task ANewVersionReplacesTheFilters()
    {
        var key = Key();
        await IngestAsync(key, "origin:enum", Station("a", "A22", true));
        await IngestAsync(key, "active:bool", Station("a", "A22", false));

        var filter = Assert.Single((await FiltersAsync($"/api/tiles/layer/{key}/filters")).EnumerateArray());
        Assert.Equal("active", filter.GetProperty("name").GetString());
        using var stale = await TileAsync($"/api/tiles/layer/{key}/{HighTile}.pbf", "origin:A22");
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
    }

    [Fact]
    public async Task OnlyTheMostFrequentValuesAreListedAndTheRestIsOther()
    {
        var key = Key();
        var features = Enumerable.Range(0, 230).Select(i => Station($"s{i}", $"O{i:D3}", true))
            .Concat([Station("t1", "O000", true), Station("t2", "O000", true), Station("long", new string('x', 300), true)]);
        await IngestAsync(key, "origin:enum", features.ToArray());

        var origin = Assert.Single((await FiltersAsync($"/api/tiles/layer/{key}/filters")).EnumerateArray());
        var values = origin.GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(LayerFilterDeclarations.MaxValues, values.Count);
        Assert.Equal(("O000", 3L), (values[0].GetProperty("value").GetString(), values[0].GetProperty("count").GetInt64()));
        Assert.Equal("O001", values[1].GetProperty("value").GetString());
        Assert.Equal("O199", values[^1].GetProperty("value").GetString());
        Assert.Equal(31, origin.GetProperty("other").GetInt64());
    }

    [Fact]
    public async Task AFailedLoadKeepsTheFiltersOfTheActiveVersion()
    {
        var key = Key();
        await IngestAsync(key, "origin:enum", Station("a", "A22", true));
        using var client = Client();
        var broken = new StringContent("{\"type\":\"Feature\"}", Encoding.UTF8, "application/geo+json-seq");
        using (var response = await client.PostAsync($"/api/layers/{key}?version=v2&filters=active:bool", broken))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await TestWait.UntilAsync(async () =>
            (await client.GetFromJsonAsync<LayerStatus>($"/api/layers/{key}"))!.Status == LayerState.failed, $"{key} to fail");

        var filter = Assert.Single((await FiltersAsync($"/api/tiles/layer/{key}/filters")).EnumerateArray());
        Assert.Equal("origin", filter.GetProperty("name").GetString());
        using var tile = await TileAsync($"/api/tiles/layer/{key}/{HighTile}.pbf", "origin:A22");
        Assert.Equal(HttpStatusCode.OK, tile.StatusCode);
    }

    [Fact]
    public async Task EqualFiltersWrittenInAnotherOrderShareOneCacheEntry()
    {
        var key = Key();
        await IngestAsync(key, "active:bool,origin:enum", Station("a", "A22", true), Station("b", "B", true, 11.3501));
        var gate = factory.Services.GetRequiredService<RenderGate>();
        var path = $"/api/tiles/layer/{key}/{LowTile}.pbf";

        (await TileAsync(path, "origin:B|A22;active:true")).Dispose();
        var renders = gate.Renders;
        (await TileAsync(path, "active:true;origin:A22|B|A22")).Dispose();

        Assert.Equal(renders, gate.Renders);
    }

    [Fact]
    public async Task AControlCharacterInAFilterIsABadRequest()
    {
        var key = Key();
        await IngestAsync(key, "origin:enum", Station("a", "A22", true));
        using var tile = await TileAsync($"/api/tiles/layer/{key}/{HighTile}.pbf", "origin:A\u000022");
        Assert.Equal(HttpStatusCode.BadRequest, tile.StatusCode);
    }

    [Fact]
    public async Task ASecondStartupTakesNoLockThatBlocksTileReads()
    {
        await using var reader = new NpgsqlConnection(factory.ConnectionString);
        await reader.OpenAsync();
        await using var transaction = await reader.BeginTransactionAsync();
        // ACCESS SHARE, what a tile read holds, conflicts only with ACCESS EXCLUSIVE: a restart that took one would wait here.
        await using (var hold = new NpgsqlCommand("LOCK TABLE layer, layer_feature IN ACCESS SHARE MODE", reader, transaction))
            await hold.ExecuteNonQueryAsync();

        var migrator = new LayerMigrator(factory.Services.GetRequiredService<NpgsqlDataSource>(), NullLogger<LayerMigrator>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await migrator.StartAsync(timeout.Token);

        await using var locks = new NpgsqlCommand("""
            SELECT count(*) FROM pg_locks WHERE mode = 'AccessExclusiveLock' AND relation IN ('layer'::regclass, 'layer_feature'::regclass)
            """, reader, transaction);
        Assert.Equal(0L, await locks.ExecuteScalarAsync());
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task APendingMigrationGivesUpALockItWaitsForAndRetriesUntilItIsFree()
    {
        var admin = Environment.GetEnvironmentVariable("GEO_TEST_CONNECTION")!;
        var database = "geo_migrate_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlConnection(admin))
        {
            await create.OpenAsync();
            await new NpgsqlCommand($"CREATE DATABASE {database}", create).ExecuteNonQueryAsync();
        }
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(admin) { Database = database }.ConnectionString);
            var logger = new ListLogger<LayerMigrator>();
            await new LayerMigrator(dataSource, logger).StartAsync(default);
            await dataSource.CreateCommand("""
                DELETE FROM layer_migration WHERE name = '003_layer_loader.sql';
                ALTER TABLE layer DROP COLUMN loader, DROP COLUMN heartbeat_at;
                """).ExecuteNonQueryAsync();

            await using var reader = await dataSource.OpenConnectionAsync();
            await using var transaction = await reader.BeginTransactionAsync();
            await new NpgsqlCommand("LOCK TABLE layer IN ACCESS SHARE MODE", reader, transaction).ExecuteNonQueryAsync();
            var migrating = new LayerMigrator(dataSource, logger).StartAsync(default);
            await TestWait.UntilAsync(() => logger.Count > 0, "the migration to give up its first lock wait");
            await transaction.RollbackAsync();
            await migrating.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(2L, await dataSource.CreateCommand(
                "SELECT count(*) FROM information_schema.columns WHERE table_name = 'layer' AND column_name IN ('loader', 'heartbeat_at')")
                .ExecuteScalarAsync());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlConnection(admin);
            await drop.OpenAsync();
            await new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", drop).ExecuteNonQueryAsync();
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Interlocked.Increment(ref _count);
    }
}
