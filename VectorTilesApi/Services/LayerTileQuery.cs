// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.RegularExpressions;

namespace OpenDataHubVectorTileApi.Services;

public partial class VectorTileService
{
    [GeneratedRegex(@"\A[A-Za-z0-9_]+(\.[A-Za-z0-9_]+|\['[A-Za-z0-9_.]+'\])*\z")]
    private static partial Regex LayerSelectorRegex();

    public static bool IsValidLayerSelector(string? selector) => selector == null ||
        selector.Split(',').All(path => LayerSelectorRegex().IsMatch(path.Trim()));

    public static string CreateLayerTileQuery(string? jsonselector, AllowedOperationMode operationMode,
        bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions = null) =>
        CreateLayerQuery(jsonselector, operationMode, cluster, displayTracksOnZoomLevel, clusterOptions, false, $"""
            WITH layer_source AS (
                SELECT f.fid AS id, f.props AS data, f.geom,
                    CASE WHEN ST_GeometryType(f.geom) IN ('ST_Point', 'ST_MultiPoint') THEN f.geom END AS point_geom
                FROM layer_feature f
                WHERE f.key = l.key AND f.generation = l.active_id AND f.layer = names.name
                    AND f.geom && {SearchGeom}
                    AND (ST_GeometryType(f.geom) = 'ST_MultiPoint' OR ST_Intersects(f.geom, {SearchGeom}))
            ), bounds AS (
            """);

    /// <summary>
    /// Builds the per-MVT-layer query over the active generations of every key in <c>@keys</c>, so features of
    /// all keys share one MVT layer and cluster together; each feature carries its <c>key</c>.
    /// </summary>
    public static string CreateLayersTileQuery(string? jsonselector, AllowedOperationMode operationMode, bool cluster,
        int displayTracksOnZoomLevel, ClusterOptions? clusterOptions = null) =>
        CreateLayerQuery(jsonselector, operationMode, cluster, displayTracksOnZoomLevel, clusterOptions, true, $"""
            WITH layer_source AS (
                SELECT f.fid AS id, f.props AS data, f.geom,
                    CASE WHEN ST_GeometryType(f.geom) IN ('ST_Point', 'ST_MultiPoint') THEN f.geom END AS point_geom,
                    f.key
                FROM layer l
                JOIN layer_feature f ON f.key = l.key AND f.generation = l.active_id
                WHERE l.key = ANY(@keys) AND f.layer = names.name
                    AND f.geom && {SearchGeom}
                    AND (ST_GeometryType(f.geom) = 'ST_MultiPoint' OR ST_Intersects(f.geom, {SearchGeom}))
            ), bounds AS (
            """);

    private static string CreateLayerQuery(string? jsonselector, AllowedOperationMode operationMode,
        bool cluster, int displayTracksOnZoomLevel, ClusterOptions? clusterOptions, bool withKey, string layerSource)
    {
        if (!IsValidLayerSelector(jsonselector))
            throw new ArgumentException("Invalid jsonselector.", nameof(jsonselector));
        if (!Enum.IsDefined(operationMode) || displayTracksOnZoomLevel is < 0 or > 22)
            throw new ArgumentOutOfRangeException(nameof(operationMode));
        if (clusterOptions is { IsValid: false })
            throw new ArgumentOutOfRangeException(nameof(clusterOptions));

        var (clusterPoints, showPoints, showTracks, threshold) = CheckOperationMode(operationMode, cluster, displayTracksOnZoomLevel);
        var (selector, clusterSelector) = jsonselector == null
            ? ("COALESCE(data->>'name', data->>'Shortname') AS data", "MIN(data)")
            : CreateJsonBSelector("layer", jsonselector);
        var query = GetQuery(0, "layer_source", null, "", "", "", selector, clusterSelector,
            "layer_source.geom", "point_geom", "", clusterPoints, showPoints, showTracks, threshold, withKey,
            clusterOptions, unlimitedWhenClustering: true);
        return query.Replace("WITH bounds AS (", layerSource).Trim().TrimEnd(';');
    }

    public static (double xmin, double ymin, double xmax, double ymax) LayerTileBounds(int x, int y, int z) => TileToBounds(x, y, z);
}
