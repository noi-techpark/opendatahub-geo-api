// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// The SQL of a layer tile: one statement that encodes one MVT layer per layer name of the active versions of
/// <c>@keys</c> and concatenates them, so every MVT layer and the generations it reads come from one snapshot.
/// Each part of the statement is one function below; the content-type tiles build their own SQL.
/// </summary>
/// <remarks>
/// Parameters: <c>@keys</c>, <c>@zoom</c>, <c>@tolerance</c> (see <see cref="TileSimplification"/>), <c>@xmin</c>, <c>@ymin</c>, <c>@xmax</c>, <c>@ymax</c> (the tile in
/// EPSG:3857) and, per filter clause <c>i</c>, <c>@filter_name_i</c>, <c>@filter_values_i</c>, <c>@filter_scope_i</c>.
/// </remarks>
internal static class LayerTileQuery
{
    /// <summary>Clusters up to this size carry their members (id, data) so clients can list them.</summary>
    public const int MaxClusterMembers = 10;

    internal const string HalfWorld = "20037508.342789244";

    // The search box is a hair wider than the tile so that no point on a tile edge is lost to rounding; which tile
    // owns a point is decided by its grid cell, not by this box. It is clamped to the Web Mercator world: past the
    // antimeridian the transform wraps and the box would invert.
    private const string SearchGeom = $"""
        ST_Transform(ST_MakeEnvelope(
            GREATEST(@xmin - (@xmax - @xmin) * 0.000001, -{HalfWorld}),
            GREATEST(@ymin - (@xmax - @xmin) * 0.000001, -{HalfWorld}),
            LEAST(@xmax + (@xmax - @xmin) * 0.000001, {HalfWorld}),
            LEAST(@ymax + (@xmax - @xmin) * 0.000001, {HalfWorld}), 3857), 4326)
        """;

    /// <summary>What shapes the statement; the parameters above carry everything else.</summary>
    public sealed record Shape(TileContent Content, bool TagsKeys, string? JsonSelector, ClusterOptions ClusterOptions,
        IReadOnlyList<LayerFilterType> FilterTypes);

    public static string Build(Shape shape)
    {
        var ctes = new List<string> { Source(shape), Bounds() };
        if (shape.Content.ShowPoints)
            ctes.AddRange([Points(shape), Clustered(shape), MvtPoints(shape)]);
        if (shape.Content.ShowTracks)
            ctes.AddRange([Tracks(shape), MvtTracks(shape)]);
        return $"""
            SELECT COALESCE(string_agg(tiles.tile, ''::bytea ORDER BY names.name), ''::bytea)
            FROM (
                SELECT DISTINCT unnest(layers) AS name FROM layer
                WHERE key = ANY(@keys) AND active_id IS NOT NULL
            ) AS names
            CROSS JOIN LATERAL (
                WITH {string.Join(",\n", ctes)}
                {Encode(shape)}
            ) AS tiles(tile)
            """;
    }

    private static string Key(Shape shape, string text) => shape.TagsKeys ? text : "";

    // Filter clauses are part of the source, so clusters, their counts and members only see the features that pass.
    // A clause filters only the key/layer pairs that declare its attribute, its scope.
    private static string Source(Shape shape) => $"""
        layer_source AS (
            SELECT f.fid AS id, f.props AS data, f.geom,
                CASE WHEN ST_GeometryType(f.geom) IN ('ST_Point', 'ST_MultiPoint') THEN f.geom END AS point_geom{Key(shape, ", f.key")}
            FROM layer l
            JOIN layer_feature f ON f.key = l.key AND f.generation = l.active_id
            WHERE l.key = ANY(@keys) AND f.layer = names.name
                AND f.geom && {SearchGeom}
                AND (ST_GeometryType(f.geom) = 'ST_MultiPoint' OR ST_Intersects(f.geom, {SearchGeom})){FilterPredicates(shape.FilterTypes)}
        )
        """;

    private static string FilterPredicates(IReadOnlyList<LayerFilterType> types) => string.Concat(types.Select((type, i) => $"""

                AND ((f.key || '/' || f.layer) <> ALL(@filter_scope_{i}) OR {type.SqlMatches("f.props", $"@filter_name_{i}", $"@filter_values_{i}")})
        """));

    private static string Bounds() => $"""
        bounds AS (
            SELECT ST_Transform(ST_MakeEnvelope(@xmin, @ymin, @xmax, @ymax, 3857), 4326) AS geom,
                {SearchGeom} AS search_geom
        )
        """;

    private static (string Select, string ClusterSelect) Data(Shape shape) =>
        shape.JsonSelector == null ? ("data->>'name' AS data", "MIN(data)") : JsonSelector.Build(shape.JsonSelector);

    // Clustering decides ownership by cell afterwards; the bounding box test lets a MultiPoint reach the tile that
    // holds its centroid even when none of its parts do. Unclustered tiles cap the points they scan at low zoom;
    // clustered ones scan every point, or cluster counts would depend on which points the cap kept.
    private static string Points(Shape shape) => $"""
        points AS (
            SELECT id,{Key(shape, " key,")} {Data(shape).Select}, point_geom AS geom
            FROM layer_source, bounds
            {(shape.Content.ClusterPoints ? ClusteredPointsInTile : UnclusteredPointsInTile)}
        )
        """;

    private const string ClusteredPointsInTile = "WHERE point_geom && bounds.search_geom";

    private const string UnclusteredPointsInTile =
        "WHERE ST_Intersects(point_geom, bounds.geom) LIMIT CASE WHEN @zoom < 8 THEN 5000 WHEN @zoom < 12 THEN 10000 ELSE NULL END";

    private static string Clustered(Shape shape) => shape.Content.ClusterPoints
        ? LayerClusterQuery.Ctes(shape.TagsKeys, Data(shape).ClusterSelect, shape.ClusterOptions)
        : $"""
            clustered AS (
                SELECT id, data, 1::bigint AS count, null::text AS members, {Key(shape, "key, null::text AS counts, ")}geom
                FROM points
            )
            """;

    private static string MvtPoints(Shape shape) => $"""
        mvt_points AS (
            SELECT c.id, c.data::text AS data, c.count, (c.count > 1) AS cluster, c.members,{Key(shape, " c.key, c.counts,")}
                ST_AsMVTGeom(c.geom, bounds.geom, 4096, 256, true) AS geom
            FROM clustered c, bounds
        )
        """;

    // ST_Simplify is orders of magnitude faster on long lines than the topology-preserving variant, which areas need
    // so that a ring never collapses into an invalid shape. A simplified line may come out null or empty; MvtTracks
    // leaves those out.
    private static string Tracks(Shape shape) => $"""
        tracks AS (
            SELECT id,{Key(shape, " key,")} {Data(shape).Select},
                CASE WHEN ST_Dimension(layer_source.geom) = 2
                    THEN ST_SimplifyPreserveTopology(layer_source.geom, @tolerance)
                    ELSE ST_Simplify(layer_source.geom, @tolerance) END AS geom
            FROM layer_source, bounds
            WHERE @zoom >= {shape.Content.TrackZoom.ToString(CultureInfo.InvariantCulture)}
                AND ST_Intersects(layer_source.geom, bounds.geom)
                AND ST_GeometryType(layer_source.geom) NOT IN ('ST_Point', 'ST_MultiPoint')
        )
        """;

    private static string MvtTracks(Shape shape) => $"""
        mvt_tracks AS (
            SELECT t.id, t.data::text AS data,{Key(shape, " t.key,")} ST_AsMVTGeom(t.geom, bounds.geom, 4096, 256, true) AS geom
            FROM tracks t, bounds
            WHERE NOT ST_IsEmpty(t.geom)
        )
        """;

    // A geom_type property tells points from tracks only when the tile can hold both. Clustered output is ordered
    // so that the same data always encodes to the same tile.
    private static string Encode(Shape shape)
    {
        var content = shape.Content;
        var geomType = content.ShowTracks ? " 'point' AS geom_type," : "";
        var parts = new List<string>();
        if (content.ShowTracks)
            parts.Add($"SELECT id, data, null::bigint AS count, false AS cluster, null::text AS members, 'track' AS geom_type, {Key(shape, "key, null::text AS counts, ")}geom FROM mvt_tracks WHERE geom IS NOT NULL");
        if (content.ShowPoints)
            parts.Add($"SELECT id, data, count, cluster, members,{geomType} {Key(shape, "key, counts, ")}geom FROM mvt_points WHERE geom IS NOT NULL");
        var order = content.ClusterPoints
            ? $"\nORDER BY {(content.ShowTracks ? "geom_type, " : "")}id{Key(shape, ", key")}, geom"
            : "";
        return $"""
            SELECT ST_AsMVT(mvtgeom.*, names.name, 4096, 'geom')
            FROM (
                {string.Join("\nUNION ALL\n", parts)}{order}
            ) mvtgeom
            """;
    }
}
