// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Npgsql;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>A filter clause bound to the key/layer pairs that declare its attribute.</summary>
public sealed record FilterBinding(string Name, LayerFilterType Type, string[] Values, string[] Scope);

/// <summary>Renders a layer tile in the database, within a slot of the <see cref="RenderGate"/>.</summary>
public sealed class LayerTileRenderer(NpgsqlDataSource dataSource, RenderGate gate)
{
    public async Task<byte[]> RenderAsync(TileRequest request, IReadOnlyList<FilterBinding> filter,
        CancellationToken cancellationToken)
    {
        using var slot = await gate.EnterAsync(cancellationToken);
        var sql = LayerTileQuery.Build(new LayerTileQuery.Shape(request.Content, request.TagsKeys, request.JsonSelector,
            request.ClusterOptions, filter.Select(f => f.Type).ToList()));
        await using var command = dataSource.CreateCommand(sql);
        var (xmin, ymin, xmax, ymax) = WebMercator.TileBounds(request.X, request.Y, request.Z);
        command.Parameters.AddWithValue("keys", request.Keys.ToArray());
        command.Parameters.AddWithValue("zoom", request.Z);
        command.Parameters.AddWithValue("tolerance", TileSimplification.Tolerance(request.Z, request.Y));
        command.Parameters.AddWithValue("xmin", xmin);
        command.Parameters.AddWithValue("ymin", ymin);
        command.Parameters.AddWithValue("xmax", xmax);
        command.Parameters.AddWithValue("ymax", ymax);
        for (var i = 0; i < filter.Count; i++)
        {
            command.Parameters.AddWithValue($"filter_name_{i}", filter[i].Name);
            command.Parameters.AddWithValue($"filter_values_{i}", filter[i].Values);
            command.Parameters.AddWithValue($"filter_scope_{i}", filter[i].Scope);
        }
        return (byte[])(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
