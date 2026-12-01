// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using OpenDataHubVectorTileApi.Services.Layers;

namespace OpenDataHubVectorTileApi.Controllers;

[ApiController]
[Route("api/tiles/layer")]
public class LayerTilesController(LayerTiles tiles, LayerFilterStore filters, ILogger<LayerTilesController> logger)
    : ControllerBase
{
    public const string MvtMediaType = "application/vnd.mapbox-vector-tile";

    private const string FilterDescription = "filter keeps the features whose attribute equals one of the listed values (for a set: holds one), " +
        "before clustering: `name:value|value;name:value`, values of one name ORed, names ANDed, `\\` escaping `\\`, `|`, `;` " +
        "and `:` inside a value. Only attributes the layer declared at ingest may be named (400 otherwise); features of MVT " +
        "layers that do not declare an attribute are not filtered by it.";

    [HttpGet("{key}/{z}/{x}/{y}.pbf")]
    [EndpointSummary("Get multi-layer MVT")]
    [EndpointDescription("The active version of one key, one MVT layer per layer name. " + FilterDescription)]
    [ProducesResponseType<byte[]>(StatusCodes.Status200OK, MvtMediaType)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError, "application/problem+json")]
    public Task<IActionResult> Get(string key, [Range(0, TileRequest.MaxZoom)] int z, [Range(0, int.MaxValue)] int x,
        [Range(0, int.MaxValue)] int y, string? jsonselector = null,
        AllowedOperationMode operationmode = AllowedOperationMode.points, bool enableclustering = true,
        [Range(0, TileRequest.MaxTrackZoom)] int displaytracksonzoomlevel = TileRequest.DefaultTrackZoom,
        [Range(ClusterOptions.MinRadius, ClusterOptions.MaxRadius)] int clusterradius = ClusterOptions.DefaultRadius,
        [Range(ClusterOptions.MinMaxZoom, ClusterOptions.MaxMaxZoom)] int clustermaxzoom = ClusterOptions.DefaultMaxZoom,
        string? filter = null, CancellationToken cancellationToken = default) =>
        !LayerKey.IsValid(key)
            ? Task.FromResult(BadKeys(LayerKey.Rule))
            : TileAsync(TileRequest.Create([key], false, z, x, y, jsonselector, operationmode, enableclustering,
                displaytracksonzoomlevel, clusterradius, clustermaxzoom, filter), cancellationToken);

    [HttpGet("{key}/filters")]
    [EndpointSummary("Get the filterable attributes of a layer")]
    [EndpointDescription("The attributes the active version declared at ingest, each with its values and the number of " +
        "features carrying each, most frequent first, at most 200; `other` counts the features of the further values. A set " +
        "is counted per element, so its counts add up to more than its features. " +
        "A layer loaded without a declaration, or not yet ready, has none.")]
    [ProducesResponseType<LayerFilters>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<IActionResult> GetFilters(string key, CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return BadKeys(LayerKey.Rule);
        var found = await filters.GetAsync(key, cancellationToken);
        return found == null ? Problem(statusCode: StatusCodes.Status404NotFound, detail: $"No layer {key}.") : Ok(found);
    }

    [HttpGet("/api/tiles/layers/filters")]
    [EndpointSummary("Get the filterable attributes of several layers merged")]
    [EndpointDescription("The filters of every given key as one list, as the merged tile applies them: counts of the same " +
        "attribute and value add up; an attribute is bool only when every key declaring it says so, and one declared set by some " +
        "keys and otherwise by others is left out. Once any key has `other` " +
        "above 0 the merged counts are lower bounds. Unknown keys are skipped.")]
    [ProducesResponseType<LayerFilters>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<IActionResult> GetMergedFilters([Required, RegularExpression(LayerKey.ListPattern)] string keys,
        CancellationToken cancellationToken)
    {
        var parsed = LayerKey.ParseList(keys);
        return parsed == null ? BadKeys(LayerKey.ListRule) : Ok(await filters.GetMergedAsync(parsed, cancellationToken));
    }

    [HttpGet("/api/tiles/layers/{z}/{x}/{y}.pbf")]
    [EndpointSummary("Get one MVT merging several layer keys")]
    [EndpointDescription("Stateless union of the active versions of the given keys. Features of every key are " +
        "merged into one MVT layer per layer name, so points cluster across keys; each feature carries its layer key " +
        "in the `key` property, a cluster the comma-separated sorted keys of its members. Every cluster also carries " +
        "`counts`, a JSON object in a string property mapping each key of its members to their number " +
        "(for example `{\"a.b\":237,\"c.d\":63}`); the values add up to `count`. Unknown or not yet loaded " +
        "keys are skipped; 204 when no key has features in the tile. jsonselector selects the `data` of every key's " +
        "features and cluster members, as on the single-key endpoint. Points are clustered on a grid: " +
        "`clusterradius` (10-200, default 50) is MapLibre's clusterRadius in 1/512 of a tile, `clustermaxzoom` " +
        "(0-24, default 16) the highest zoom that clusters; above it only points at identical coordinates stay merged. " +
        FilterDescription)]
    [ProducesResponseType<byte[]>(StatusCodes.Status200OK, MvtMediaType)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError, "application/problem+json")]
    public Task<IActionResult> GetMerged(
        [Required, RegularExpression(LayerKey.ListPattern)] string keys,
        [Range(0, TileRequest.MaxZoom)] int z, [Range(0, int.MaxValue)] int x, [Range(0, int.MaxValue)] int y,
        string? jsonselector = null, AllowedOperationMode operationmode = AllowedOperationMode.points, bool enableclustering = true,
        [Range(0, TileRequest.MaxTrackZoom)] int displaytracksonzoomlevel = TileRequest.DefaultTrackZoom,
        [Range(ClusterOptions.MinRadius, ClusterOptions.MaxRadius)] int clusterradius = ClusterOptions.DefaultRadius,
        [Range(ClusterOptions.MinMaxZoom, ClusterOptions.MaxMaxZoom)] int clustermaxzoom = ClusterOptions.DefaultMaxZoom,
        string? filter = null, CancellationToken cancellationToken = default) =>
        LayerKey.ParseList(keys) is not { } parsed
            ? Task.FromResult(BadKeys(LayerKey.ListRule))
            : TileAsync(TileRequest.Create(parsed, true, z, x, y, jsonselector, operationmode, enableclustering,
                displaytracksonzoomlevel, clusterradius, clustermaxzoom, filter), cancellationToken);

    private IActionResult BadKeys(string rule) => Problem(statusCode: StatusCodes.Status400BadRequest, detail: rule);

    private async Task<IActionResult> TileAsync((TileRequest? Request, string? Error) created, CancellationToken cancellationToken)
    {
        if (created.Request is not { } request)
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: created.Error);
        try
        {
            var (tile, error) = await tiles.GetAsync(request, cancellationToken);
            if (tile == null)
                return Problem(statusCode: StatusCodes.Status400BadRequest, detail: error);
            return tile.Length == 0 ? NoContent() : File(tile, MvtMediaType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error generating layer tile for {Keys}/{Z}/{X}/{Y}", string.Join(',', request.Keys),
                request.Z, request.X, request.Y);
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Error generating vector tile.");
        }
    }
}
