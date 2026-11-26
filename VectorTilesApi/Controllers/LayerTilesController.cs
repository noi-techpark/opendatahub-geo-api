// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;

namespace OpenDataHubVectorTileApi.Controllers;

[ApiController]
[Route("api/tiles/layer")]
public class LayerTilesController(LayerStore store, ILogger<LayerTilesController> logger) : ControllerBase
{
    public const string MvtMediaType = "application/vnd.mapbox-vector-tile";
    private const int MaxMergedZoom = 24;

    private const string FilterDescription = "filter keeps the features whose attribute equals one of the listed values, " +
        "before clustering: `name:value|value;name:value`, values of one name ORed, names ANDed, `\\` escaping `\\`, `|`, `;` " +
        "and `:` inside a value. Only attributes the layer declared at ingest may be named (400 otherwise); features of MVT " +
        "layers that do not declare an attribute are not filtered by it.";

    [HttpGet("{key}/{z}/{x}/{y}.pbf")]
    [EndpointSummary("Get multi-layer MVT")]
    [EndpointDescription("The active version of one key, one MVT layer per layer name. " + FilterDescription)]
    public async Task<IActionResult> Get(string key, int z, int x, int y, string? jsonselector = null,
        AllowedOperationMode operationmode = AllowedOperationMode.points, bool enableclustering = true,
        int displaytracksonzoomlevel = 12, int clusterradius = ClusterOptions.DefaultRadius,
        int clustermaxzoom = ClusterOptions.DefaultMaxZoom, string? filter = null, CancellationToken cancellationToken = default)
    {
        var clusterOptions = new ClusterOptions(clusterradius, clustermaxzoom);
        if (!LayerKey.IsValid(key) || z is < 0 or > 22 || x < 0 || y < 0 || x >= (1 << z) || y >= (1 << z) ||
            !Enum.IsDefined(operationmode) || displaytracksonzoomlevel is < 0 or > 22 ||
            !clusterOptions.IsValid || !VectorTileService.IsValidLayerSelector(jsonselector))
            return BadRequest("Invalid key, tile coordinates, operationmode, displaytracksonzoomlevel, clusterradius, clustermaxzoom or jsonselector.");
        var (parsedFilter, filterError) = TileFilter.Parse(filter);
        if (filterError != null)
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: filterError);
        try
        {
            var tile = await store.GetTileAsync(key, z, x, y, jsonselector, operationmode,
                enableclustering, displaytracksonzoomlevel, clusterOptions, parsedFilter, cancellationToken);
            return tile.Length == 0 ? NoContent() : File(tile, "application/x-protobuf");
        }
        catch (LayerFilterException ex)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error generating layer tile for {Key}/{Z}/{X}/{Y}", key, z, x, y);
            return StatusCode(500, "Error generating vector tile");
        }
    }

    [HttpGet("{key}/filters")]
    [EndpointSummary("Get the filterable attributes of a layer")]
    [EndpointDescription("The attributes the active version declared at ingest, each with its values and the number of " +
        "features carrying each, most frequent first, at most 200; `other` counts the features of the further values. " +
        "A layer loaded without a declaration, or not yet ready, has none.")]
    [ProducesResponseType<LayerFilters>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<IActionResult> GetFilters(string key, CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "key must match [a-z0-9.-]{1,128}.");
        var filters = await store.GetFiltersAsync(key, cancellationToken);
        return filters == null ? Problem(statusCode: StatusCodes.Status404NotFound, detail: $"No layer {key}.") : Ok(filters);
    }

    [HttpGet("/api/tiles/layers/filters")]
    [EndpointSummary("Get the filterable attributes of several layers merged")]
    [EndpointDescription("The filters of every given key as one list, as the merged tile applies them: counts of the same " +
        "attribute and value add up; an attribute is bool only when every key declaring it says so. Once any key has `other` " +
        "above 0 the merged counts are lower bounds. Unknown keys are skipped.")]
    [ProducesResponseType<LayerFilters>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<IActionResult> GetMergedFilters([Required, RegularExpression(LayerKey.ListPattern)] string keys,
        CancellationToken cancellationToken)
    {
        var parsed = LayerKey.ParseList(keys);
        if (parsed == null)
            return Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"keys must be 1 to {LayerKey.MaxListLength} comma-separated keys matching [a-z0-9.-]{1,128}.");
        return Ok(await store.GetMergedFiltersAsync(parsed, cancellationToken));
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
    public async Task<IActionResult> GetMerged(
        [Required, RegularExpression(LayerKey.ListPattern)] string keys,
        [Range(0, MaxMergedZoom)] int z, [Range(0, int.MaxValue)] int x, [Range(0, int.MaxValue)] int y,
        string? jsonselector = null, AllowedOperationMode operationmode = AllowedOperationMode.points, bool enableclustering = true,
        [Range(0, 22)] int displaytracksonzoomlevel = 12,
        [Range(ClusterOptions.MinRadius, ClusterOptions.MaxRadius)] int clusterradius = ClusterOptions.DefaultRadius,
        [Range(ClusterOptions.MinMaxZoom, ClusterOptions.MaxMaxZoom)] int clustermaxzoom = ClusterOptions.DefaultMaxZoom,
        string? filter = null, CancellationToken cancellationToken = default)
    {
        var clusterOptions = new ClusterOptions(clusterradius, clustermaxzoom);
        var parsed = LayerKey.ParseList(keys);
        if (parsed == null)
            return Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"keys must be 1 to {LayerKey.MaxListLength} comma-separated keys matching [a-z0-9.-]{1,128}.");
        if (z is < 0 or > MaxMergedZoom || x < 0 || y < 0 || x >= (1 << z) || y >= (1 << z) ||
            !Enum.IsDefined(operationmode) || displaytracksonzoomlevel is < 0 or > 22 ||
            !clusterOptions.IsValid || !VectorTileService.IsValidLayerSelector(jsonselector))
            return Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: "Invalid tile coordinates, operationmode, displaytracksonzoomlevel, clusterradius, clustermaxzoom or jsonselector.");
        var (parsedFilter, filterError) = TileFilter.Parse(filter);
        if (filterError != null)
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: filterError);
        try
        {
            var tile = await store.GetMergedTileAsync(parsed, z, x, y, jsonselector, operationmode,
                enableclustering, displaytracksonzoomlevel, clusterOptions, parsedFilter, cancellationToken);
            return tile.Length == 0 ? NoContent() : File(tile, MvtMediaType);
        }
        catch (LayerFilterException ex)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error generating merged layer tile for {Keys}/{Z}/{X}/{Y}", keys, z, x, y);
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Error generating vector tile.");
        }
    }
}
