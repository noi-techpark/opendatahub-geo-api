// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>Serves layer tiles: reads the active versions, binds the filter, and renders through the cache.</summary>
public sealed class LayerTiles(LayerRepository layers, TileCache cache, LayerTileRenderer renderer)
{
    /// <summary>The tile, empty when no key has an active version or no feature lies in the tile.</summary>
    /// <returns>The tile, or the problem detail of a filter that the active versions do not allow.</returns>
    public async Task<(byte[]? Tile, string? Error)> GetAsync(TileRequest request, CancellationToken cancellationToken)
    {
        var active = await layers.ActiveLayersAsync(request.Keys, cancellationToken);
        if (active.Count == 0)
            return ([], null);
        var (bindings, error) = Bind(request.Filter, active);
        if (error != null)
            return (null, error);
        var tile = await cache.GetOrRenderAsync(Identity(request, active),
            token => renderer.RenderAsync(request, bindings!, token), cancellationToken);
        return (tile, null);
    }

    // Every clause must name an attribute that at least one of the active versions declares; its scope is the layers
    // of the versions that declare it, read in one statement with the generations that identify the tile. The render
    // reads the active versions again: a swap in between renders the newer version with the older scope, cached under
    // the older identity, which no request names once it reads the swap.
    private static (List<FilterBinding>? Bindings, string? Error) Bind(TileFilter? filter, List<ActiveLayer> active)
    {
        var bindings = new List<FilterBinding>();
        foreach (var clause in filter?.Clauses ?? [])
        {
            var declarations = active
                .SelectMany(l => l.Filters.Where(f => f.Name == clause.Name).Select(f => (l.Key, Declaration: f)))
                .ToList();
            if (declarations.Count == 0)
                return (null, $"filter names {clause.Name}, which no requested layer declares as filterable.");
            var type = LayerFilterType.Merge(declarations.Select(d => d.Declaration.FilterType));
            if (type == null)
            {
                var types = declarations.Select(d => d.Declaration.Type).Distinct().Order(StringComparer.Ordinal);
                return (null, $"{clause.Name} is declared as {string.Join(" and ", types)} by the requested layers; " +
                    "a set does not merge with another type, so request those layers apart.");
            }
            if (!clause.Values.All(type.Accepts))
                return (null, $"{clause.Name} is {type}: its values are {type.ValuesDescription}.");
            bindings.Add(new FilterBinding(clause.Name, type, clause.Values,
                declarations.SelectMany(d => (d.Declaration.Layers ?? []).Select(layer => $"{d.Key}/{layer}")).ToArray()));
        }
        return (bindings, null);
    }

    // A swap publishes a new generation, so a tile cached under the previous one is never served again. A tile
    // rendered after the generation was read can only be newer than its identity says, never older.
    // Settings that cannot change the tile are left out, so equivalent requests share an entry: the cluster settings
    // only matter as the cells per tile and whether the zoom is on the grid, and the track threshold only in
    // pointsandtracks mode. The identity is hashed, so a list of 100 keys costs 64 characters.
    private static string Identity(TileRequest request, List<ActiveLayer> active)
    {
        var options = request.ClusterOptions;
        var clustering = request.Cluster && request.Mode != AllowedOperationMode.tracks
            ? request.Z <= options.MaxZoom ? $"grid{options.CellsPerTile}" : "identical"
            : "none";
        var tracks = request.Mode == AllowedOperationMode.pointsandtracks ? request.TrackZoom : 0;
        var generations = (request.TagsKeys ? "merged:" : "single:") + string.Join(',', active.Select(a => $"{a.Key}@{a.Generation}"));
        var identity = $"{generations}|{request.Z}/{request.X}/{request.Y}|{request.JsonSelector}|{request.Mode}|" +
            $"{clustering}|{tracks}|{request.Filter?.Canonical}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
}
