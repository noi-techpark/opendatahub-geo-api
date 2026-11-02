// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.AspNetCore.Mvc;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;

namespace OpenDataHubVectorTileApi.Controllers;

[ApiController]
[Route("api/tiles/layer")]
public class LayerTilesController(LayerStore store, ILogger<LayerTilesController> logger) : ControllerBase
{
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
}
