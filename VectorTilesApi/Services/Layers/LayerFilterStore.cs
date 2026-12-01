// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Npgsql;
using NpgsqlTypes;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>The filter declaration of each active version and the counts of its values.</summary>
public sealed class LayerFilterStore(NpgsqlDataSource dataSource)
{
    // Counts each declared attribute over the features of the layers that carry it, a set once per element. Values are
    // ranked in the database so that only the listed ones and one sum per attribute leave it, however many distinct
    // values a layer has.
    private static readonly string CountSql = $"""
        WITH counted AS (
            SELECT d.name, v.value, count(*) AS n,
                length(v.value) <= @max_length AND {LayerFilterType.SqlAccepts("d.type", "v.value")} AS listable
            FROM jsonb_to_recordset(@declared) AS d(name text, type text, layers text[])
            JOIN layer_feature f ON f.key = @key AND f.generation = @request AND f.layer = ANY(d.layers)
            CROSS JOIN LATERAL {LayerFilterType.SqlValues("d.type", "f.props -> d.name")} AS v(value)
            WHERE v.value IS NOT NULL
            GROUP BY d.name, d.type, v.value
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
        """;

    /// <summary>
    /// Stores the declaration of the version being swapped in and the counts of its values, in the transaction of
    /// the swap, so a version's tiles and its filters are published together. A declaration without layers covers
    /// every layer of the version.
    /// </summary>
    public async Task PublishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key,
        Guid requestId, List<LayerFilterDeclaration> declared, string[] layers, CancellationToken cancellationToken)
    {
        var resolved = declared.Select(d => d with { Layers = d.Layers ?? layers }).ToList();
        var declaration = LayerJson.Serialize(resolved);
        var values = resolved.ToDictionary(d => d.Name, _ => new List<LayerFilterValue>());
        var other = resolved.ToDictionary(d => d.Name, _ => 0L);
        if (resolved.Count > 0)
        {
            await using var count = new NpgsqlCommand(CountSql, connection, transaction);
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
        update.Parameters.AddWithValue("values", NpgsqlDbType.Jsonb, LayerJson.Serialize(summaries));
        update.Parameters.AddWithValue("key", key);
        update.Parameters.AddWithValue("request", requestId);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The filters of the active version; null for an unknown key, none before the first version is ready.</summary>
    public async Task<LayerFilters?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT filter_values FROM layer WHERE key = @key");
        command.Parameters.AddWithValue("key", key);
        return await command.ExecuteScalarAsync(cancellationToken) is string values
            ? new LayerFilters(LayerJson.Deserialize<List<LayerFilterSummary>>(values))
            : null;
    }

    /// <summary>The filters of several keys merged as the merged tile applies them; unknown keys are skipped.</summary>
    public async Task<LayerFilters> GetMergedAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT filter_values FROM layer WHERE key = ANY(@keys)");
        command.Parameters.AddWithValue("keys", keys.ToArray());
        var all = new List<LayerFilterSummary>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                all.AddRange(LayerJson.Deserialize<List<LayerFilterSummary>>(reader.GetString(0)));
        return LayerFilterDeclarations.Merge(all);
    }
}
