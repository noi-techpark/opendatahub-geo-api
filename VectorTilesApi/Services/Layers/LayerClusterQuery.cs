// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// The CTEs that turn <c>points (id, [key,] data, geom)</c> into <c>clustered (id, data, count, members, [key,
/// counts,] geom)</c> on a grid.
/// </summary>
/// <remarks>
/// Up to <see cref="ClusterOptions.MaxZoom"/> every point falls into a cell of a grid laid over the world (a whole
/// number of cells per tile edge, so neighbouring tiles agree). Above it only points with identical coordinates
/// share a cell, since zooming in can never separate them. A tile keeps only the points whose cell lies in it, so a
/// point on a shared edge is counted by exactly one tile. A MultiPoint is reduced to its centroid.
/// <para>
/// The owned points are materialised once. One hash aggregate per cell (and key) yields the count, the mean position
/// and the keys without touching <c>data</c>; only cells of up to <see cref="LayerTileQuery.MaxClusterMembers"/>
/// points are read again for <c>data</c> and <c>members</c>, so no sort ever carries the properties of every point.
/// The OFFSET 0 barriers make PostgreSQL evaluate the centroid and the grid coordinates once per point instead of
/// once per use, and the COALESCE keeps the small-cell test a hashed subplan: with the planner's row estimates for
/// these CTEs a semi-join degrades to a nested loop over every point.
/// </para>
/// </remarks>
internal static class LayerClusterQuery
{
    private const string HalfWorld = LayerTileQuery.HalfWorld;
    private const string MaxLatitude = "85.0511287798";

    /// <param name="tagsKeys">Points carry <c>key</c>; clusters then carry the sorted keys and <c>counts</c>.</param>
    /// <param name="clusterSelect">The aggregate that picks <c>data</c> for a cell of one point.</param>
    public static string Ctes(bool tagsKeys, string clusterSelect, ClusterOptions options) => string.Join(",\n",
        Located(tagsKeys), Gridded(options), Owned(tagsKeys, options),
        tagsKeys ? GroupedPerKey() : Grouped(), Small(tagsKeys, clusterSelect), Clustered(tagsKeys));

    private static string Key(bool tagsKeys, string text) => tagsKeys ? text : "";

    private static string Located(bool tagsKeys) => $"""
        located AS (
            SELECT p.id,{Key(tagsKeys, " p.key,")} p.data, ST_X(c.centroid) AS lon, ST_Y(c.centroid) AS lat
            FROM points p
            CROSS JOIN LATERAL (SELECT ST_Centroid(p.geom) AS centroid OFFSET 0) c
            OFFSET 0
        )
        """;

    private static string Gridded(ClusterOptions options)
    {
        var cells = options.CellsPerTile.ToString(CultureInfo.InvariantCulture);
        var lat = $"LEAST(GREATEST(loc.lat, -{MaxLatitude}), {MaxLatitude})";
        return $"""
            gridded AS (
                SELECT loc.*,
                    LEAST(GREATEST(floor((loc.lon + 180.0) / 360.0 * power(2.0::float8, @zoom) * {cells}), 0),
                        power(2.0::float8, @zoom) * {cells} - 1) AS grid_x,
                    LEAST(GREATEST(floor((0.5 - ln((1 + sin(radians({lat}))) / (1 - sin(radians({lat})))) / (4 * pi())) *
                        power(2.0::float8, @zoom) * {cells}), 0), power(2.0::float8, @zoom) * {cells} - 1) AS grid_y
                FROM located loc
                OFFSET 0
            )
            """;
    }

    private static string Owned(bool tagsKeys, ClusterOptions options)
    {
        var cells = options.CellsPerTile.ToString(CultureInfo.InvariantCulture);
        var maxZoom = options.MaxZoom.ToString(CultureInfo.InvariantCulture);
        return $"""
            owned AS MATERIALIZED (
                SELECT g.id,{Key(tagsKeys, " g.key,")} g.data, g.lon, g.lat,
                    CASE WHEN @zoom <= {maxZoom} THEN g.grid_x ELSE g.lon END AS cell_x,
                    CASE WHEN @zoom <= {maxZoom} THEN g.grid_y ELSE g.lat END AS cell_y
                FROM gridded g
                WHERE floor(g.grid_x / {cells}) = round((@xmin + {HalfWorld}) / (@xmax - @xmin))
                    AND floor(g.grid_y / {cells}) = round(({HalfWorld} - @ymax) / (@xmax - @xmin))
            )
            """;
    }

    private static string Grouped() => """
        grouped AS (
            SELECT cell_x, cell_y, MIN(id) AS id, COUNT(*) AS count,
                ST_SetSRID(ST_MakePoint(AVG(lon), AVG(lat)), 4326) AS geom
            FROM owned
            GROUP BY cell_x, cell_y
        )
        """;

    // Per cell and key first, so the mean and the key list come from tiny rows and no aggregate holds an array of keys
    // or of properties.
    private static string GroupedPerKey() => """
        per_key AS (
            SELECT cell_x, cell_y, key, MIN(id) AS id, COUNT(*) AS n, SUM(lon) AS sum_lon, SUM(lat) AS sum_lat
            FROM owned
            GROUP BY cell_x, cell_y, key
        ),
        grouped AS (
            SELECT cell_x, cell_y, MIN(id) AS id, SUM(n)::bigint AS count,
                string_agg(key, ',' ORDER BY key COLLATE "C") AS key,
                '{' || string_agg(to_json(key)::text || ':' || n, ',' ORDER BY key COLLATE "C") || '}' AS counts,
                ST_SetSRID(ST_MakePoint(SUM(sum_lon) / SUM(n), SUM(sum_lat) / SUM(n)), 4326) AS geom
            FROM per_key
            GROUP BY cell_x, cell_y
        )
        """;

    private const string KeyList = " array_agg(o.key ORDER BY o.key COLLATE \"C\") AS key_list,";

    // A small cell is aggregated again straight from the owned points, with everything in one aggregate, and joined
    // to nothing: a join of the two aggregates degrades to a nested loop that re-runs this one per cell.
    private static string Small(bool tagsKeys, string clusterSelect) => $"""
        small AS (
            SELECT MIN(o.id) AS id, COUNT(*) AS count,{Key(tagsKeys, KeyList)}
                CASE WHEN COUNT(*) = 1 THEN {clusterSelect} END AS data,
                CASE WHEN COUNT(*) > 1
                    THEN jsonb_agg(jsonb_build_object('id', o.id, {Key(tagsKeys, "'key', o.key, ")}'data', o.data) ORDER BY o.id{Key(tagsKeys, ", o.key")})::text
                END AS members,
                ST_SetSRID(ST_MakePoint(AVG(o.lon), AVG(o.lat)), 4326) AS geom
            FROM owned o
            WHERE COALESCE((o.cell_x, o.cell_y) IN (SELECT cell_x, cell_y FROM grouped WHERE count <= {LayerTileQuery.MaxClusterMembers}), false)
            GROUP BY o.cell_x, o.cell_y
        )
        """;

    private static string Clustered(bool tagsKeys) => tagsKeys
        ? $$"""
            clustered AS (
                SELECT g.id, null AS data, g.count, null::text AS members, g.key, CASE WHEN g.count > 1 THEN g.counts END AS counts, g.geom
                FROM grouped g
                WHERE g.count > {{LayerTileQuery.MaxClusterMembers}}
                UNION ALL
                SELECT s.id, s.data, s.count, s.members, COALESCE(k.key, s.key_list[1]) AS key, k.counts, s.geom
                FROM small s
                LEFT JOIN LATERAL (
                    SELECT string_agg(per_key.key, ',' ORDER BY per_key.key COLLATE "C") AS key,
                        '{' || string_agg(to_json(per_key.key)::text || ':' || per_key.n, ',' ORDER BY per_key.key COLLATE "C") || '}' AS counts
                    FROM (SELECT key, COUNT(*) AS n FROM unnest(s.key_list) AS key GROUP BY key) per_key
                    WHERE s.count > 1
                ) k ON true
            )
            """
        : $"""
            clustered AS (
                SELECT g.id, null AS data, g.count, null::text AS members, g.geom
                FROM grouped g
                WHERE g.count > {LayerTileQuery.MaxClusterMembers}
                UNION ALL
                SELECT s.id, s.data, s.count, s.members, s.geom
                FROM small s
            )
            """;
}
