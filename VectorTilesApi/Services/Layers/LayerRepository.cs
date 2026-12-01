// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Npgsql;
using NpgsqlTypes;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>The active version of a key as a tile reads it: the generation and the filters it declared.</summary>
public sealed record ActiveLayer(string Key, Guid Generation, List<LayerFilterDeclaration> Filters);

/// <summary>
/// The rows of <c>layer</c> and the writes of a load: begin, batches, swap or failure, and the cleaning of loads
/// whose instance stopped. Every write names its load by request id and holds the layer row, so a load that was
/// superseded, deleted or cleaned can no longer write.
/// </summary>
public sealed class LayerRepository(NpgsqlDataSource dataSource, LayerFilterStore filters)
{
    private const string Loading = nameof(LayerState.loading);
    private const string Ready = nameof(LayerState.ready);
    private const string Failed = nameof(LayerState.failed);

    /// <summary>Names the loads of this instance in <c>layer.loader</c>; unique per process.</summary>
    public string Loader { get; } = $"{Environment.MachineName}/{Guid.NewGuid():N}";

    public async Task<LayerStatus> BeginAsync(string key, string version, Guid requestId,
        IReadOnlyList<LayerFilterDeclaration> declarations, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            INSERT INTO layer (key, version, request_id, status, pending_filters, loader, heartbeat_at)
            VALUES (@key, @version, @request, '{Loading}', @filters, @loader, clock_timestamp())
            ON CONFLICT (key) DO UPDATE SET version = EXCLUDED.version, request_id = EXCLUDED.request_id,
                status = '{Loading}', error = NULL, pending_filters = EXCLUDED.pending_filters,
                loader = EXCLUDED.loader, heartbeat_at = EXCLUDED.heartbeat_at
            RETURNING key, version, status, feature_count, bounds, layers, error;
            """);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("filters", NpgsqlDbType.Jsonb, LayerJson.Serialize(declarations));
        command.Parameters.AddWithValue("loader", Loader);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadStatus(reader);
    }

    public async Task<LayerStatus?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT key, version, status, feature_count, bounds, layers, error FROM layer WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadStatus(reader) : null;
    }

    /// <summary>The key of every layer row, whatever the state of its latest load, in ordinal order.</summary>
    public async Task<string[]> KeysAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT key FROM layer ORDER BY key COLLATE \"C\"");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
            keys.Add(reader.GetString(0));
        return [.. keys];
    }

    private static LayerStatus ReadStatus(NpgsqlDataReader reader) => new(reader.GetString(0), reader.GetString(1),
        Enum.Parse<LayerState>(reader.GetString(2)), reader.GetInt64(3),
        reader.IsDBNull(4) ? null : reader.GetFieldValue<double[]>(4),
        reader.GetFieldValue<string[]>(5), reader.IsDBNull(6) ? null : reader.GetString(6));

    /// <summary>Writes one batch and renews the load; false when the load is no longer the key's loading version.</summary>
    public async Task<bool> AppendAsync(string key, string version, Guid requestId, List<LayerFeature> features,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // The row lock prevents a batch from writing behind a swap, a DELETE or a cleaning.
        await using var command = new NpgsqlCommand($"""
            UPDATE layer SET heartbeat_at = clock_timestamp()
            WHERE key = @key AND request_id = @request AND status = '{Loading}'
            RETURNING key
            """, connection, transaction);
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
        command.Parameters.AddWithValue("features", NpgsqlDbType.Jsonb, LayerJson.Serialize(features));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Makes the load the active version, with its statistics and filter counts, and removes every other
    /// generation, in one transaction; false when the load is no longer the key's loading version.
    /// </summary>
    public async Task<bool> PublishAsync(string key, Guid requestId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE layer SET active_id = @request, status = '{Ready}', error = NULL,
                feature_count = stats.count, bounds = stats.bounds, layers = stats.layers
            FROM (
                SELECT count(*) AS count,
                    CASE WHEN count(*) > 0 THEN ARRAY[ST_XMin(ST_Extent(geom)), ST_YMin(ST_Extent(geom)),
                        ST_XMax(ST_Extent(geom)), ST_YMax(ST_Extent(geom))] END AS bounds,
                    COALESCE(array_agg(DISTINCT layer ORDER BY layer), ARRAY[]::text[]) AS layers
                FROM layer_feature WHERE key = @key AND generation = @request
            ) stats
            WHERE key = @key AND request_id = @request AND status = '{Loading}'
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
            declared = LayerJson.Deserialize<List<LayerFilterDeclaration>>(reader.GetString(0));
            layers = reader.GetFieldValue<string[]>(1);
        }
        await filters.PublishAsync(connection, transaction, key, requestId, declared, layers, cancellationToken);
        command.CommandText = "DELETE FROM layer_feature WHERE key = @key AND generation <> @request";
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>Records the failure of a load that is still loading and removes what it wrote.</summary>
    public async Task FailAsync(string key, Guid requestId, string error, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE layer SET status = '{Failed}', error = @error
            WHERE key = @key AND request_id = @request AND status = '{Loading}';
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
        await using var command = dataSource.CreateCommand("DELETE FROM layer WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Renews the loads of this instance, queued ones included. A row locked by a batch or a swap is skipped: the
    /// batch renews it itself, and nobody can clean a row while it is locked.
    /// </summary>
    public async Task RenewAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE layer SET heartbeat_at = clock_timestamp()
            WHERE key IN (SELECT key FROM layer WHERE status = '{Loading}' AND loader = @loader FOR UPDATE SKIP LOCKED)
            """);
        command.Parameters.AddWithValue("loader", Loader);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Fails the loads that no instance renewed within <paramref name="staleAfter"/>, whichever instance they
    /// belonged to, and removes what they wrote. A load whose row is locked is being written, so it is left alone.
    /// </summary>
    /// <returns>The keys whose load was failed.</returns>
    public async Task<List<string>> FailStaleLoadsAsync(TimeSpan staleAfter, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            WITH stale AS (
                UPDATE layer SET status = '{Failed}', error = 'Ingest interrupted: the instance loading it stopped.'
                WHERE key IN (
                    SELECT key FROM layer
                    WHERE status = '{Loading}' AND (heartbeat_at IS NULL OR heartbeat_at < clock_timestamp() - @stale)
                    FOR UPDATE SKIP LOCKED)
                RETURNING key, request_id, active_id
            ), removed AS (
                DELETE FROM layer_feature f USING stale
                WHERE f.key = stale.key AND f.generation = stale.request_id
                    AND f.generation IS DISTINCT FROM stale.active_id
            )
            SELECT key FROM stale ORDER BY key
            """);
        command.Parameters.AddWithValue("stale", staleAfter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
            keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>
    /// Removes features that belong neither to a key's active version nor to its loading version: what a superseded
    /// load whose instance stopped, or a failure whose cleanup did not finish, left behind.
    /// </summary>
    /// <remarks>
    /// The generations of each key are found by skipping through the primary key index, one probe per generation,
    /// so the cleaning reads no feature rows but the ones it deletes and can run periodically on large tables.
    /// </remarks>
    public async Task DeleteOrphanedFeaturesAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            WITH RECURSIVE generations AS (
                SELECT l.key, (SELECT f.generation FROM layer_feature f WHERE f.key = l.key
                    ORDER BY f.generation LIMIT 1) AS generation
                FROM layer l
                UNION ALL
                SELECT g.key, (SELECT f.generation FROM layer_feature f WHERE f.key = g.key AND f.generation > g.generation
                    ORDER BY f.generation LIMIT 1)
                FROM generations g
                WHERE g.generation IS NOT NULL
            ), orphans AS (
                SELECT g.key, g.generation FROM generations g JOIN layer l ON l.key = g.key
                WHERE g.generation IS NOT NULL AND g.generation IS DISTINCT FROM l.active_id
                    AND (l.status <> '{Loading}' OR g.generation <> l.request_id)
            )
            DELETE FROM layer_feature f USING orphans o
            WHERE f.key = o.key AND f.generation = o.generation
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The active versions among <paramref name="keys"/>, in key order; keys without one are left out.</summary>
    public async Task<List<ActiveLayer>> ActiveLayersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT key, active_id, filters FROM layer WHERE key = ANY(@keys) AND active_id IS NOT NULL ORDER BY key COLLATE \"C\"");
        command.Parameters.AddWithValue("keys", keys.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var active = new List<ActiveLayer>();
        while (await reader.ReadAsync(cancellationToken))
            active.Add(new ActiveLayer(reader.GetString(0), reader.GetGuid(1),
                LayerJson.Deserialize<List<LayerFilterDeclaration>>(reader.GetString(2))));
        return active;
    }
}
