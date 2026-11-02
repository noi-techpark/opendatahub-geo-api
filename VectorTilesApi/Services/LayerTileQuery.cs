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
        bool cluster, int displayTracksOnZoomLevel)
    {
        if (!IsValidLayerSelector(jsonselector))
            throw new ArgumentException("Invalid jsonselector.", nameof(jsonselector));
        if (!Enum.IsDefined(operationMode) || displayTracksOnZoomLevel is < 0 or > 22)
            throw new ArgumentOutOfRangeException(nameof(operationMode));

        var (clusterPoints, showPoints, showTracks, threshold) = CheckOperationMode(operationMode, cluster, displayTracksOnZoomLevel);
        var (selector, clusterSelector) = jsonselector == null
            ? ("COALESCE(data->>'name', data->>'Shortname') AS data", "MIN(data)")
            : CreateJsonBSelector("layer", jsonselector);
        var query = GetQuery(0, "layer_source", null, "", "", "", selector, clusterSelector,
            "layer_source.geom", "point_geom", "", clusterPoints, showPoints, showTracks, threshold);
        return query.Replace("WITH bounds AS (", """
            WITH layer_source AS (
                SELECT f.fid AS id, f.props AS data, f.geom,
                    CASE WHEN ST_GeometryType(f.geom) IN ('ST_Point', 'ST_MultiPoint') THEN f.geom END AS point_geom
                FROM layer_feature f
                WHERE f.key = l.key AND f.generation = l.active_id AND f.layer = names.name
                    AND ST_Intersects(f.geom,
                        ST_Transform(ST_MakeEnvelope(@xmin, @ymin, @xmax, @ymax, 3857), 4326))
            ), bounds AS (
            """).Trim().TrimEnd(';');
    }

    public static (double xmin, double ymin, double xmax, double ymax) LayerTileBounds(int x, int y, int z) => TileToBounds(x, y, z);
}
