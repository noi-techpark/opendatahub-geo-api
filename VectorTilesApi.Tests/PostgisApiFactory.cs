// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using OpenDataHubVectorTileApi.Services.Layers;
using Xunit;

namespace VectorTilesApi.Tests;

[CollectionDefinition("PostGIS")]
public class PostgisCollection : ICollectionFixture<PostgisApiFactory> { }

public class PostgisApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Token = "local-test-ingest-token";
    public const long MaxBodyBytes = 16 * 1024 * 1024;
    private readonly string _database = "geo_test_" + Guid.NewGuid().ToString("N");
    private string _adminConnection = "";
    public string ConnectionString { get; private set; } = "";
    public string SpoolDirectory { get; } = Path.Combine(Path.GetTempPath(), "geo-test-spool-" + Guid.NewGuid().ToString("N"));

    private Func<Stream, Stream>? _wrapNextSpool;

    /// <summary>Wraps the next spool file opened by the loader; lets a test hold a load in progress.</summary>
    public void WrapNextSpool(Func<Stream, Stream> wrap) => _wrapNextSpool = wrap;

    public async Task InitializeAsync()
    {
        _adminConnection = Environment.GetEnvironmentVariable("GEO_TEST_CONNECTION")
            ?? throw new InvalidOperationException("GEO_TEST_CONNECTION must point to a disposable local PostGIS container.");
        await using var admin = new NpgsqlConnection(_adminConnection);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {_database}", admin);
        await create.ExecuteNonQueryAsync();
        ConnectionString = new NpgsqlConnectionStringBuilder(_adminConnection) { Database = _database }.ConnectionString;
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var seed = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "legacy.sql")), connection);
        await seed.ExecuteNonQueryAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PG_CONNECTION"] = ConnectionString,
            ["GEO_INGEST_TOKEN"] = Token,
            ["GEO_INGEST_SPOOL_DIR"] = SpoolDirectory,
            ["GEO_INGEST_MAX_BODY_BYTES"] = MaxBodyBytes.ToString(),
            ["GEO_TILE_CACHE_SECONDS"] = "60"
        }));
        builder.ConfigureServices(services => services.AddSingleton<LayerSpool>(provider => new WrappingSpool(this,
            provider.GetRequiredService<LayerOptions>(), provider.GetRequiredService<ILogger<LayerSpool>>())));
    }

    public LayerRepository Layers => Services.GetRequiredService<LayerRepository>();

    /// <summary>The tile path with its own cache and render cap over this database, as a fresh instance has it.</summary>
    public TileStack NewTiles(int cacheSeconds, long cacheBytes = 64L * 1024 * 1024, int renderConcurrency = 8) =>
        new(Services.GetRequiredService<NpgsqlDataSource>(), Layers, cacheSeconds, cacheBytes, renderConcurrency);

    public sealed class TileStack : IDisposable
    {
        public TileCache Cache { get; }
        public RenderGate Gate { get; }
        public LayerTiles Tiles { get; }

        public TileStack(NpgsqlDataSource dataSource, LayerRepository layers, int cacheSeconds, long cacheBytes, int renderConcurrency)
        {
            Cache = new TileCache(TimeSpan.FromSeconds(cacheSeconds), cacheBytes);
            Gate = new RenderGate(renderConcurrency, 100);
            Tiles = new LayerTiles(layers, Cache, new LayerTileRenderer(dataSource, Gate));
        }

        /// <summary>A merged tile of <paramref name="keys"/> with the endpoint's defaults unless given.</summary>
        public async Task<byte[]> MergedAsync(string[] keys, int z, int x, int y, string? jsonselector = null,
            AllowedOperationMode mode = AllowedOperationMode.points, int trackZoom = TileRequest.DefaultTrackZoom,
            ClusterOptions? clusterOptions = null, CancellationToken cancellationToken = default)
        {
            var options = clusterOptions ?? ClusterOptions.Default;
            var (request, error) = TileRequest.Create(keys, true, z, x, y, jsonselector, mode, true, trackZoom,
                options.Radius, options.MaxZoom, null);
            Assert.Null(error);
            var (tile, tileError) = await Tiles.GetAsync(request!, cancellationToken);
            Assert.Null(tileError);
            return tile!;
        }

        public void Dispose() => Cache.Dispose();
    }

    public string[] SpoolFiles() => Directory.Exists(SpoolDirectory) ? Directory.GetFiles(SpoolDirectory, "*.geojsonseq") : [];

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(_adminConnection);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
        if (Directory.Exists(SpoolDirectory))
            Directory.Delete(SpoolDirectory, true);
    }

    private sealed class WrappingSpool(PostgisApiFactory factory, LayerOptions options, ILogger<LayerSpool> logger)
        : LayerSpool(options, logger)
    {
        public override Stream Open(string path)
        {
            var stream = base.Open(path);
            var wrap = Interlocked.Exchange(ref factory._wrapNextSpool, null);
            return wrap == null ? stream : wrap(stream);
        }
    }
}
