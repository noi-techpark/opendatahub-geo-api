// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services;

public sealed class LayerStore : IDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly MemoryCache _tileCache;
    private readonly TimeSpan _tileCacheTtl;
    private readonly Dictionary<string, InFlightRender> _rendering = [];
    private const int DefaultRenderConcurrency = 8;
    private readonly SemaphoreSlim _renderSlots;
    private readonly int _renderConcurrency;

    // One database render that every caller of the same tile waits on; it is cancelled when the last one leaves.
    private sealed class InFlightRender(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<byte[]> Task { get; set; } = System.Threading.Tasks.Task.FromResult<byte[]>([]);
        public int Waiters { get; set; }
        public bool Abandoned { get; set; }
    }

    public LayerStore(IConfiguration configuration)
    {
        _tileCacheTtl = TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue("GEO_TILE_CACHE_SECONDS", 60)));
        _tileCache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = Math.Max(1, configuration.GetValue("GEO_TILE_CACHE_MAX_BYTES", 64L * 1024 * 1024)),
            TrackStatistics = true
        });
        var connectionString = configuration["PG_CONNECTION"] ?? configuration.GetConnectionString("PostgreSQL")
            ?? throw new InvalidOperationException("PG_CONNECTION or ConnectionStrings:PostgreSQL is required.");
        // Tile queries are short, and their row estimates are rough enough to trigger JIT compilation that costs
        // more than the query and cannot be cancelled while it runs.
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        builder.Options = $"{builder.Options} -c jit=off".Trim();
        _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        // The work is in the database, so the cap does not follow this process's CPU count; it stays below the pool
        // so that reads of layer status and ingest always find a connection.
        _renderConcurrency = Math.Clamp(
            configuration.GetValue("GEO_TILE_RENDER_CONCURRENCY", DefaultRenderConcurrency),
            1, Math.Max(1, builder.MaxPoolSize - 2));
        _renderSlots = new SemaphoreSlim(_renderConcurrency);
    }

    private long _renders;

    /// <summary>Tiles rendered by the database since start, cache hits and shared renders excluded.</summary>
    public long TileRenders => Interlocked.Read(ref _renders);

    private int _activeRenders;
    private int _peakRenders;

    /// <summary>Renders holding a database slot right now, and the most that did at once.</summary>
    public (int Active, int Peak) RenderConcurrency => (Volatile.Read(ref _activeRenders), Volatile.Read(ref _peakRenders));

    /// <summary>Renders that callers are still waiting for.</summary>
    public int InFlightRenders
    {
        get { lock (_rendering) return _rendering.Count; }
    }

    /// <summary>Entries and accounted bytes currently held by the tile cache.</summary>
    public (long Entries, long Bytes) TileCacheUsage
    {
        get
        {
            var statistics = _tileCache.GetCurrentStatistics();
            return (statistics?.CurrentEntryCount ?? 0, statistics?.CurrentEstimatedSize ?? 0);
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var migration = connection.CreateCommand();
        migration.Transaction = transaction;
        using var stream = typeof(LayerStore).Assembly.GetManifestResourceStream("OpenDataHubVectorTileApi.Migrations.001_layers.sql")!;
        using var reader = new StreamReader(stream);
        migration.CommandText = "SELECT pg_advisory_xact_lock(17304820);\n" + await reader.ReadToEndAsync(cancellationToken);
        await migration.ExecuteNonQueryAsync(cancellationToken);
        migration.CommandText = """
            UPDATE layer SET status = 'failed', error = 'Ingest interrupted by service restart.' WHERE status = 'loading';
            DELETE FROM layer_feature f USING layer l
            WHERE f.key = l.key AND f.generation IS DISTINCT FROM l.active_id;
            """;
        await migration.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<LayerStatus> BeginAsync(string key, string version, Guid requestId, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            INSERT INTO layer (key, version, request_id, status) VALUES (@key, @version, @request, 'loading')
            ON CONFLICT (key) DO UPDATE SET version = EXCLUDED.version, request_id = EXCLUDED.request_id,
                status = 'loading', error = NULL
            RETURNING key, version, status, feature_count, bounds, layers, error;
            """);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("request", requestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadStatus(reader);
    }

    public async Task<LayerStatus?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            SELECT key, version, status, feature_count, bounds, layers, error FROM layer WHERE key = @key;
            """);
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadStatus(reader) : null;
    }

    private static LayerStatus ReadStatus(NpgsqlDataReader reader) => new(reader.GetString(0), reader.GetString(1),
        reader.GetString(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<double[]>(4),
        reader.GetFieldValue<string[]>(5), reader.IsDBNull(6) ? null : reader.GetString(6));

    public async Task<bool> AppendAsync(string key, string version, Guid requestId, List<LayerFeature> features,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // The row lock prevents a batch from writing behind a swap or DELETE.
        await using var command = new NpgsqlCommand("SELECT key FROM layer WHERE key = @key AND request_id = @request FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("request", requestId);
        if (await command.ExecuteScalarAsync(cancellationToken) == null)
            return false;

        command.CommandText = """
            INSERT INTO layer_feature (key, generation, version, layer, fid, geom, props)
            SELECT @key, @request, @version, f.layer, f.fid,
                ST_SetSRID(ST_GeomFromGeoJSON(f.geometry::text), 4326), f.props
            FROM jsonb_to_recordset(@features) AS f(layer text, fid text, geometry jsonb, props jsonb);
            """;
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("features", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(features,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> PublishAsync(string key, Guid requestId, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE layer SET active_id = @request, status = 'ready', error = NULL,
                feature_count = stats.count, bounds = stats.bounds, layers = stats.layers
            FROM (
                SELECT count(*) AS count,
                    CASE WHEN count(*) > 0 THEN ARRAY[ST_XMin(ST_Extent(geom)), ST_YMin(ST_Extent(geom)),
                        ST_XMax(ST_Extent(geom)), ST_YMax(ST_Extent(geom))] END AS bounds,
                    COALESCE(array_agg(DISTINCT layer ORDER BY layer), '{}'::text[]) AS layers
                FROM layer_feature WHERE key = @key AND generation = @request
            ) stats
            WHERE key = @key AND request_id = @request;
            """, connection, transaction);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("request", requestId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            return false;
        command.CommandText = "DELETE FROM layer_feature WHERE key = @key AND generation <> @request";
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task FailAsync(string key, Guid requestId, string error, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE layer SET status = 'failed', error = @error WHERE key = @key AND request_id = @request;
            DELETE FROM layer_feature WHERE key = @key AND generation = @request
                AND generation IS DISTINCT FROM (SELECT active_id FROM layer WHERE key = @key);
            """, connection, transaction);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("error", error);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("DELETE FROM layer WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<byte[]> GetTileAsync(string key, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        CancellationToken cancellationToken)
    {
        var generation = await ActiveGenerationAsync(key, cancellationToken);
        if (generation == null)
            return [];
        var cacheKey = TileCacheKey($"single:{key}@{generation}", z, x, y, jsonselector, operationMode, cluster,
            displayTracksOnZoomLevel, clusterOptions);
        return await CachedTileAsync(cacheKey, token => RenderTileAsync(key, z, x, y, jsonselector, operationMode,
            cluster, displayTracksOnZoomLevel, clusterOptions, token), cancellationToken);
    }

    public async Task<byte[]> GetMergedTileAsync(IReadOnlyCollection<string> keys, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        CancellationToken cancellationToken)
    {
        var generations = await ActiveGenerationsAsync(keys, cancellationToken);
        if (generations.Count == 0)
            return [];
        var cacheKey = TileCacheKey("merged:" + string.Join(',', generations.Select(g => $"{g.Key}@{g.Generation}")), z, x, y,
            jsonselector, operationMode, cluster, displayTracksOnZoomLevel, clusterOptions);
        return await CachedTileAsync(cacheKey, token => RenderMergedTileAsync(keys, z, x, y, jsonselector, operationMode,
            cluster, displayTracksOnZoomLevel, clusterOptions, token), cancellationToken);
    }

    private async Task<Guid?> ActiveGenerationAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("SELECT active_id FROM layer WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private async Task<List<(string Key, Guid Generation)>> ActiveGenerationsAsync(IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(
            "SELECT key, active_id FROM layer WHERE key = ANY(@keys) AND active_id IS NOT NULL ORDER BY key COLLATE \"C\"");
        command.Parameters.AddWithValue("keys", keys.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var generations = new List<(string, Guid)>();
        while (await reader.ReadAsync(cancellationToken))
            generations.Add((reader.GetString(0), reader.GetGuid(1)));
        return generations;
    }

    // A swap publishes a new generation, so a tile cached under the previous one is never served again. A tile
    // rendered after the generation was read can only be newer than its cache key says, never older.
    // Settings that cannot change the tile are left out, so equivalent requests share an entry: the cluster
    // settings only matter as the cells per tile and whether the zoom is on the grid, and the track threshold
    // only in pointsandtracks mode. The key is hashed, so a list of 100 keys costs 64 characters.
    private static string TileCacheKey(string generations, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions)
    {
        var options = clusterOptions ?? ClusterOptions.Default;
        var clustering = cluster && operationMode != AllowedOperationMode.tracks
            ? z <= options.MaxZoom ? $"grid{options.CellsPerTile}" : "identical"
            : "none";
        var tracks = operationMode == AllowedOperationMode.pointsandtracks ? displayTracksOnZoomLevel : 0;
        var identity = $"{generations}|{z}/{x}/{y}|{jsonselector}|{operationMode}|{clustering}|{tracks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    // Counted per entry: the tile, the key (UTF-16) and the bookkeeping of the cache entry itself.
    private const int EntryOverheadBytes = 256;

    private async Task<byte[]> CachedTileAsync(string cacheKey, Func<CancellationToken, Task<byte[]>> render,
        CancellationToken cancellationToken)
    {
        if (_tileCacheTtl == TimeSpan.Zero)
            return await render(cancellationToken);
        if (_tileCache.TryGetValue(cacheKey, out byte[]? cached) && cached != null)
            return cached;

        // Concurrent misses share one render. It belongs to no single caller: it stops only when the last one
        // gives up, so abandoned requests do not leave queries running on the database.
        InFlightRender flight;
        lock (_rendering)
        {
            if (!_rendering.TryGetValue(cacheKey, out flight!) || flight.Abandoned)
            {
                flight = new InFlightRender(new CancellationTokenSource());
                flight.Task = RenderAndCacheAsync(cacheKey, flight, render);
                _rendering[cacheKey] = flight;
            }
            flight.Waiters++;
        }
        try
        {
            return await flight.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            var abandon = false;
            lock (_rendering)
            {
                if (--flight.Waiters == 0 && !flight.Task.IsCompleted)
                    abandon = flight.Abandoned = true;
            }
            // Cancelled outside the lock: the flag already keeps new callers off this render, and Cancel runs callbacks.
            if (abandon)
                flight.Cancellation.Cancel();
        }
    }

    private async Task<byte[]> RenderAndCacheAsync(string cacheKey, InFlightRender flight,
        Func<CancellationToken, Task<byte[]>> render)
    {
        try
        {
            var tile = await Task.Run(() => render(flight.Cancellation.Token));
            _tileCache.Set(cacheKey, tile, new MemoryCacheEntryOptions
            {
                Size = tile.Length + cacheKey.Length * sizeof(char) + EntryOverheadBytes,
                AbsoluteExpirationRelativeToNow = _tileCacheTtl
            });
            return tile;
        }
        finally
        {
            lock (_rendering)
            {
                if (_rendering.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, flight))
                    _rendering.Remove(cacheKey);
            }
        }
    }

    private async Task<IAsyncDisposable> AcquireRenderSlotAsync(CancellationToken cancellationToken)
    {
        await _renderSlots.WaitAsync(cancellationToken);
        var active = Interlocked.Increment(ref _activeRenders);
        int peak;
        while (active > (peak = Volatile.Read(ref _peakRenders)) && Interlocked.CompareExchange(ref _peakRenders, active, peak) != peak) { }
        Interlocked.Increment(ref _renders);
        return new RenderSlot(this);
    }

    private sealed class RenderSlot(LayerStore store) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Interlocked.Decrement(ref store._activeRenders);
            store._renderSlots.Release();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<byte[]> RenderTileAsync(string key, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        CancellationToken cancellationToken)
    {
        await using var slot = await AcquireRenderSlotAsync(cancellationToken);
        var innerQuery = VectorTileService.CreateLayerTileQuery(jsonselector, operationMode, cluster, displayTracksOnZoomLevel,
            clusterOptions).Replace("@mvt_layer", "names.name");
        // One statement keeps the active generation and every MVT layer on the same MVCC snapshot.
        await using var command = _dataSource.CreateCommand($"""
            SELECT COALESCE(string_agg(tiles.tile, ''::bytea ORDER BY names.name), ''::bytea)
            FROM layer l CROSS JOIN LATERAL unnest(l.layers) AS names(name)
            CROSS JOIN LATERAL ({innerQuery}) AS tiles(tile)
            WHERE l.key = @key AND l.active_id IS NOT NULL;
            """);
        var (xmin, ymin, xmax, ymax) = VectorTileService.LayerTileBounds(x, y, z);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("zoom", z);
        command.Parameters.AddWithValue("xmin", xmin);
        command.Parameters.AddWithValue("ymin", ymin);
        command.Parameters.AddWithValue("xmax", xmax);
        command.Parameters.AddWithValue("ymax", ymax);
        return (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<byte[]> RenderMergedTileAsync(IReadOnlyCollection<string> keys, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        CancellationToken cancellationToken)
    {
        await using var slot = await AcquireRenderSlotAsync(cancellationToken);
        var innerQuery = VectorTileService.CreateLayersTileQuery(jsonselector, operationMode, cluster, displayTracksOnZoomLevel,
            clusterOptions).Replace("@mvt_layer", "names.name");
        // One statement reads every key's active generation on the same MVCC snapshot. Layer names are
        // deduplicated across keys because an MVT tile must not repeat a layer name.
        await using var command = _dataSource.CreateCommand($"""
            SELECT COALESCE(string_agg(tiles.tile, ''::bytea ORDER BY names.name), ''::bytea)
            FROM (
                SELECT DISTINCT unnest(layers) AS name FROM layer
                WHERE key = ANY(@keys) AND active_id IS NOT NULL
            ) AS names
            CROSS JOIN LATERAL ({innerQuery}) AS tiles(tile);
            """);
        var (xmin, ymin, xmax, ymax) = VectorTileService.LayerTileBounds(x, y, z);
        command.Parameters.AddWithValue("keys", keys.ToArray());
        command.Parameters.AddWithValue("zoom", z);
        command.Parameters.AddWithValue("xmin", xmin);
        command.Parameters.AddWithValue("ymin", ymin);
        command.Parameters.AddWithValue("xmax", xmax);
        command.Parameters.AddWithValue("ymax", ymax);
        return (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public void Dispose()
    {
        _tileCache.Dispose();
        _dataSource.Dispose();
    }
}
