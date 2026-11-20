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

    [HttpGet("{key}/{z}/{x}/{y}.pbf")]
    public async Task<IActionResult> Get(string key, int z, int x, int y, string? jsonselector = null,
        AllowedOperationMode operationmode = AllowedOperationMode.points, bool enableclustering = true,
        int displaytracksonzoomlevel = 12, CancellationToken cancellationToken = default)
    {
        if (!LayerKey.IsValid(key) || z is < 0 or > 22 || x < 0 || y < 0 || x >= (1 << z) || y >= (1 << z) ||
            !Enum.IsDefined(operationmode) || displaytracksonzoomlevel is < 0 or > 22 ||
            !VectorTileService.IsValidLayerSelector(jsonselector))
            return BadRequest("Invalid key, tile coordinates, operationmode, displaytracksonzoomlevel or jsonselector.");
        try
        {
            var tile = await store.GetTileAsync(key, z, x, y, jsonselector, operationmode,
                enableclustering, displaytracksonzoomlevel, cancellationToken);
            return tile.Length == 0 ? NoContent() : File(tile, "application/x-protobuf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error generating layer tile for {Key}/{Z}/{X}/{Y}", key, z, x, y);
            return StatusCode(500, "Error generating vector tile");
        }
    }

    [HttpGet("/api/tiles/layers/{z}/{x}/{y}.pbf")]
    [EndpointSummary("Get one MVT merging several layer keys")]
    [EndpointDescription("Stateless union of the active versions of the given keys. Features of every key are " +
        "merged into one MVT layer per layer name, so points cluster across keys; each feature carries its layer key " +
        "in the `key` property, a cluster the comma-separated sorted keys of its members. Unknown or not yet loaded " +
        "keys are skipped; 204 when no key has features in the tile. jsonselector selects the `data` of every key's " +
        "features and cluster members, as on the single-key endpoint.")]
    [ProducesResponseType<byte[]>(StatusCodes.Status200OK, MvtMediaType)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError, "application/problem+json")]
    public async Task<IActionResult> GetMerged(
        [Required, RegularExpression(LayerKey.ListPattern)] string keys,
        [Range(0, MaxMergedZoom)] int z, [Range(0, int.MaxValue)] int x, [Range(0, int.MaxValue)] int y,
        string? jsonselector = null, AllowedOperationMode operationmode = AllowedOperationMode.points, bool enableclustering = true,
        [Range(0, 22)] int displaytracksonzoomlevel = 12, CancellationToken cancellationToken = default)
    {
        var parsed = LayerKey.ParseList(keys);
        if (parsed == null)
            return Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"keys must be 1 to {LayerKey.MaxListLength} comma-separated keys matching [a-z0-9.-]+.");
        if (z is < 0 or > MaxMergedZoom || x < 0 || y < 0 || x >= (1 << z) || y >= (1 << z) ||
            !Enum.IsDefined(operationmode) || displaytracksonzoomlevel is < 0 or > 22 ||
            !VectorTileService.IsValidLayerSelector(jsonselector))
            return Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: "Invalid tile coordinates, operationmode, displaytracksonzoomlevel or jsonselector.");
        try
        {
            var tile = await store.GetMergedTileAsync(parsed, z, x, y, jsonselector, operationmode,
                enableclustering, displaytracksonzoomlevel, cancellationToken);
            return tile.Length == 0 ? NoContent() : File(tile, MvtMediaType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error generating merged layer tile for {Keys}/{Z}/{X}/{Y}", keys, z, x, y);
            return Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Error generating vector tile.");
        }
    }
}
