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
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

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

    // Each script runs once and is recorded in layer_migration: even an IF NOT EXISTS DDL locks its table (ALTER TABLE
    // in AccessExclusive mode), which a restart must not do to the tables tiles read. The cleanup runs after the
    // migration commits, so it holds only row locks.
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT pg_advisory_xact_lock(17304820);
                CREATE TABLE IF NOT EXISTS layer_migration (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now());
                """, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
            foreach (var (name, script) in await MigrationsAsync(cancellationToken))
            {
                command.CommandText = "SELECT EXISTS (SELECT 1 FROM layer_migration WHERE name = @name)";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("name", name);
                if (await command.ExecuteScalarAsync(cancellationToken) is true)
                    continue;
                command.CommandText = script + "\nINSERT INTO layer_migration (name) VALUES (@name);";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        await using var cleanup = new NpgsqlCommand("""
            UPDATE layer SET status = 'failed', error = 'Ingest interrupted by service restart.' WHERE status = 'loading';
            DELETE FROM layer_feature f USING layer l
            WHERE f.key = l.key AND f.generation IS DISTINCT FROM l.active_id;
            """, connection);
        await cleanup.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<(string Name, string Script)>> MigrationsAsync(CancellationToken cancellationToken)
    {
        const string prefix = "OpenDataHubVectorTileApi.Migrations.";
        var assembly = typeof(LayerStore).Assembly;
        var migrations = new List<(string, string)>();
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith(prefix) && n.EndsWith(".sql")).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            migrations.Add((resource[prefix.Length..], await reader.ReadToEndAsync(cancellationToken)));
        }
        return migrations;
    }

    public async Task<LayerStatus> BeginAsync(string key, string version, Guid requestId,
        IReadOnlyList<LayerFilterDeclaration> filters, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            INSERT INTO layer (key, version, request_id, status, pending_filters)
            VALUES (@key, @version, @request, 'loading', @filters)
            ON CONFLICT (key) DO UPDATE SET version = EXCLUDED.version, request_id = EXCLUDED.request_id,
                status = 'loading', error = NULL, pending_filters = EXCLUDED.pending_filters
            RETURNING key, version, status, feature_count, bounds, layers, error;
            """);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("filters", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(filters, JsonOptions));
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
        command.Parameters.AddWithValue("features", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(features, JsonOptions));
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
            WHERE key = @key AND request_id = @request
            RETURNING layer.pending_filters, layer.layers;
            """, connection, transaction);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("request", requestId);
        List<LayerFilterDeclaration> declared;
        string[] layers;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return false;
            declared = JsonSerializer.Deserialize<List<LayerFilterDeclaration>>(reader.GetString(0), JsonOptions) ?? [];
            layers = reader.GetFieldValue<string[]>(1);
        }
        await PublishFiltersAsync(connection, transaction, key, requestId, declared, layers, cancellationToken);
        command.CommandText = "DELETE FROM layer_feature WHERE key = @key AND generation <> @request";
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // Counts each declared attribute over the features of the layers that carry it, in the transaction of the swap,
    // so a version's tiles and its filters are published together. Values are ranked in the database so that only
    // the listed ones and one sum per attribute leave it, however many distinct values a layer has.
    private static async Task PublishFiltersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key,
        Guid requestId, List<LayerFilterDeclaration> declared, string[] layers, CancellationToken cancellationToken)
    {
        var resolved = declared.Select(d => d with { Layers = d.Layers ?? layers }).ToList();
        var declaration = JsonSerializer.Serialize(resolved, JsonOptions);
        var values = resolved.ToDictionary(d => d.Name, _ => new List<LayerFilterValue>());
        var other = resolved.ToDictionary(d => d.Name, _ => 0L);
        if (resolved.Count > 0)
        {
            await using var count = new NpgsqlCommand("""
                WITH counted AS (
                    SELECT d.name, f.props ->> d.name AS value, count(*) AS n,
                        length(f.props ->> d.name) <= @max_length
                            AND (d.type <> 'bool' OR f.props ->> d.name IN ('true', 'false')) AS listable
                    FROM jsonb_to_recordset(@declared) AS d(name text, type text, layers text[])
                    JOIN layer_feature f ON f.key = @key AND f.generation = @request AND f.layer = ANY(d.layers)
                    WHERE f.props ->> d.name IS NOT NULL
                    GROUP BY d.name, d.type, value
                ), ranked AS (
                    SELECT name, value, n, listable AND row_number() OVER (
                        PARTITION BY name, listable ORDER BY n DESC, value COLLATE "C") <= @max_values AS listed
                    FROM counted
                )
                SELECT name, value, n FROM (
                    SELECT name, value, n, 0 AS part FROM ranked WHERE listed
                    UNION ALL
                    SELECT name, NULL, sum(n)::bigint, 1 FROM ranked WHERE NOT listed GROUP BY name
                ) rows
                ORDER BY name, part, n DESC, value COLLATE "C";
                """, connection, transaction);
            count.Parameters.AddWithValue("declared", NpgsqlDbType.Jsonb, declaration);
            count.Parameters.AddWithValue("key", key);
            count.Parameters.AddWithValue("request", requestId);
            count.Parameters.AddWithValue("max_length", LayerFilterDeclarations.MaxValueLength);
            count.Parameters.AddWithValue("max_values", LayerFilterDeclarations.MaxValues);
            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(0);
                if (reader.IsDBNull(1))
                    other[name] = reader.GetInt64(2);
                else
                    values[name].Add(new LayerFilterValue(reader.GetString(1), reader.GetInt64(2)));
            }
        }
        var summaries = resolved.Select(d => new LayerFilterSummary(d.Name, d.Type, values[d.Name], other[d.Name])).ToList();
        await using var update = new NpgsqlCommand(
            "UPDATE layer SET filters = @declared, filter_values = @values WHERE key = @key AND request_id = @request",
            connection, transaction);
        update.Parameters.AddWithValue("declared", NpgsqlDbType.Jsonb, declaration);
        update.Parameters.AddWithValue("values", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(summaries, JsonOptions));
        update.Parameters.AddWithValue("key", key);
        update.Parameters.AddWithValue("request", requestId);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The filters of the active version; null for an unknown key, none before the first version is ready.</summary>
    public async Task<LayerFilters?> GetFiltersAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("SELECT filter_values FROM layer WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteScalarAsync(cancellationToken) is string values
            ? new LayerFilters(JsonSerializer.Deserialize<List<LayerFilterSummary>>(values, JsonOptions) ?? [])
            : null;
    }

    /// <summary>
    /// The filters of several keys as one: counts of the same attribute and value add up, and an attribute is
    /// <c>bool</c> only when every key declaring it says so. Unknown keys are skipped.
    /// </summary>
    public async Task<LayerFilters> GetMergedFiltersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("SELECT filter_values FROM layer WHERE key = ANY(@keys)");
        command.Parameters.AddWithValue("keys", keys.ToArray());
        var all = new List<LayerFilterSummary>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                all.AddRange(JsonSerializer.Deserialize<List<LayerFilterSummary>>(reader.GetString(0), JsonOptions) ?? []);
        return new LayerFilters(all.GroupBy(s => s.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var type = g.All(s => s.Type == LayerFilterDeclarations.Bool) ? LayerFilterDeclarations.Bool : LayerFilterDeclarations.Enum;
                var merged = LayerFilterDeclarations.Summarize(g.Key, type, g.SelectMany(s => s.Values));
                return merged with { Other = merged.Other + g.Sum(s => s.Other) };
            }).ToList());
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
        TileFilter? filter, CancellationToken cancellationToken)
    {
        var generations = await ActiveGenerationsAsync([key], cancellationToken);
        if (generations.Count == 0)
            return [];
        var bindings = BindFilter(filter, generations);
        var cacheKey = TileCacheKey($"single:{key}@{generations[0].Generation}", z, x, y, jsonselector, operationMode, cluster,
            displayTracksOnZoomLevel, clusterOptions, filter);
        return await CachedTileAsync(cacheKey, token => RenderTileAsync(key, z, x, y, jsonselector, operationMode,
            cluster, displayTracksOnZoomLevel, clusterOptions, bindings, token), cancellationToken);
    }

    public async Task<byte[]> GetMergedTileAsync(IReadOnlyCollection<string> keys, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        TileFilter? filter, CancellationToken cancellationToken)
    {
        var generations = await ActiveGenerationsAsync(keys, cancellationToken);
        if (generations.Count == 0)
            return [];
        var bindings = BindFilter(filter, generations);
        var cacheKey = TileCacheKey("merged:" + string.Join(',', generations.Select(g => $"{g.Key}@{g.Generation}")), z, x, y,
            jsonselector, operationMode, cluster, displayTracksOnZoomLevel, clusterOptions, filter);
        return await CachedTileAsync(cacheKey, token => RenderMergedTileAsync(keys, z, x, y, jsonselector, operationMode,
            cluster, displayTracksOnZoomLevel, clusterOptions, bindings, token), cancellationToken);
    }

    private sealed record ActiveLayer(string Key, Guid Generation, List<LayerFilterDeclaration> Filters);

    private sealed record FilterBinding(string Name, string[] Values, string[] Scope);

    private async Task<List<ActiveLayer>> ActiveGenerationsAsync(IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(
            "SELECT key, active_id, filters FROM layer WHERE key = ANY(@keys) AND active_id IS NOT NULL ORDER BY key COLLATE \"C\"");
        command.Parameters.AddWithValue("keys", keys.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var generations = new List<ActiveLayer>();
        while (await reader.ReadAsync(cancellationToken))
            generations.Add(new ActiveLayer(reader.GetString(0), reader.GetGuid(1),
                JsonSerializer.Deserialize<List<LayerFilterDeclaration>>(reader.GetString(2), JsonOptions) ?? []));
        return generations;
    }

    // Every clause must name an attribute that at least one of the active versions declares; its scope is the layers
    // of the versions that declare it, read with the generation, so a tile and its filter scope come from one version.
    private static List<FilterBinding> BindFilter(TileFilter? filter, List<ActiveLayer> layers)
    {
        if (filter == null)
            return [];
        var bindings = new List<FilterBinding>();
        foreach (var clause in filter.Clauses)
        {
            var declarations = layers.SelectMany(l => l.Filters.Where(f => f.Name == clause.Name).Select(f => (l.Key, Declaration: f))).ToList();
            if (declarations.Count == 0)
                throw new LayerFilterException($"filter names {clause.Name}, which no requested layer declares as filterable.");
            if (declarations.All(d => d.Declaration.Type == LayerFilterDeclarations.Bool) &&
                clause.Values.Any(v => v is not ("true" or "false")))
                throw new LayerFilterException($"{clause.Name} is bool: its values are true and false.");
            bindings.Add(new FilterBinding(clause.Name, clause.Values,
                declarations.SelectMany(d => (d.Declaration.Layers ?? []).Select(layer => $"{d.Key}/{layer}")).ToArray()));
        }
        return bindings;
    }

    private static void AddFilterParameters(NpgsqlCommand command, List<FilterBinding> bindings)
    {
        for (var i = 0; i < bindings.Count; i++)
        {
            command.Parameters.AddWithValue($"filter_name_{i}", bindings[i].Name);
            command.Parameters.AddWithValue($"filter_values_{i}", bindings[i].Values);
            command.Parameters.AddWithValue($"filter_scope_{i}", bindings[i].Scope);
        }
    }

    // A swap publishes a new generation, so a tile cached under the previous one is never served again. A tile
    // rendered after the generation was read can only be newer than its cache key says, never older.
    // Settings that cannot change the tile are left out, so equivalent requests share an entry: the cluster
    // settings only matter as the cells per tile and whether the zoom is on the grid, and the track threshold
    // only in pointsandtracks mode. The key is hashed, so a list of 100 keys costs 64 characters.
    private static string TileCacheKey(string generations, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        TileFilter? filter)
    {
        var options = clusterOptions ?? ClusterOptions.Default;
        var clustering = cluster && operationMode != AllowedOperationMode.tracks
            ? z <= options.MaxZoom ? $"grid{options.CellsPerTile}" : "identical"
            : "none";
        var tracks = operationMode == AllowedOperationMode.pointsandtracks ? displayTracksOnZoomLevel : 0;
        var identity = $"{generations}|{z}/{x}/{y}|{jsonselector}|{operationMode}|{clustering}|{tracks}|{filter?.Canonical}";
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
        List<FilterBinding> filter, CancellationToken cancellationToken)
    {
        await using var slot = await AcquireRenderSlotAsync(cancellationToken);
        var innerQuery = VectorTileService.CreateLayerTileQuery(jsonselector, operationMode, cluster, displayTracksOnZoomLevel,
            clusterOptions, filter.Count).Replace("@mvt_layer", "names.name");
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
        AddFilterParameters(command, filter);
        return (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<byte[]> RenderMergedTileAsync(IReadOnlyCollection<string> keys, int z, int x, int y, string? jsonselector,
        AllowedOperationMode operationMode, bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions,
        List<FilterBinding> filter, CancellationToken cancellationToken)
    {
        await using var slot = await AcquireRenderSlotAsync(cancellationToken);
        var innerQuery = VectorTileService.CreateLayersTileQuery(jsonselector, operationMode, cluster, displayTracksOnZoomLevel,
            clusterOptions, filter.Count).Replace("@mvt_layer", "names.name");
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
        AddFilterParameters(command, filter);
        return (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public void Dispose()
    {
        _tileCache.Dispose();
        _dataSource.Dispose();
    }
}
