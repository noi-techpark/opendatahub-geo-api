// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;

namespace OpenDataHubVectorTileApi.Controllers;

[ApiController]
[Route("api/layers")]
public class LayersController(LayerStore store, LayerIngestService ingest, IConfiguration configuration) : ControllerBase
{
    [HttpPost("{key}")]
    public async Task<IActionResult> Post(string key, [FromBody] LayerIngestRequest request, CancellationToken cancellationToken)
    {
        if (!IsAuthorized())
            return Unauthorized();
        if (!LayerKey.IsValid(key))
            return BadRequest("key must match [a-z0-9.-]+.");
        if (string.IsNullOrWhiteSpace(request.Version) ||
            !Uri.TryCreate(request.Source, UriKind.Absolute, out var source) ||
            (source.Scheme != Uri.UriSchemeHttp && source.Scheme != Uri.UriSchemeHttps))
            return BadRequest("source must be an HTTP(S) URL and version must be a non-empty string.");
        var status = await ingest.IngestAsync(key, request, cancellationToken);
        return AcceptedAtAction(nameof(Get), new { key }, status);
    }

    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return BadRequest("key must match [a-z0-9.-]+.");
        var status = await store.GetAsync(key, cancellationToken);
        return status == null ? NotFound() : Ok(status);
    }

    [HttpDelete("{key}")]
    public async Task<IActionResult> Delete(string key, CancellationToken cancellationToken)
    {
        if (!IsAuthorized())
            return Unauthorized();
        if (!LayerKey.IsValid(key))
            return BadRequest("key must match [a-z0-9.-]+.");
        await ingest.DeleteAsync(key, cancellationToken);
        return NoContent();
    }

    private bool IsAuthorized()
    {
        var expected = configuration["GEO_INGEST_TOKEN"];
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(expected) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }
}
