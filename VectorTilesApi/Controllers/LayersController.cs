// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.OpenApi;
using OpenDataHubVectorTileApi.Services;

namespace OpenDataHubVectorTileApi.Controllers;

[ApiController]
[Route("api/layers")]
public class LayersController(LayerStore store, LayerIngestService ingest, LayerSpool spool,
    IConfiguration configuration) : ControllerBase
{
    public const string GeoJsonSeqMediaType = "application/geo+json-seq";
    private const int MaxVersionLength = 256;

    /// <summary>Spools the GeoJSONSeq body to disk and loads it in the background.</summary>
    [HttpPost("{key}")]
    [StreamedRequestBody(GeoJsonSeqMediaType, "version")]
    [ProducesResponseType<LayerStatus>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> Post(string key, [FromQuery] string? version, [FromQuery] string? filters,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized())
            return Unauthorized();
        if (!LayerKey.IsValid(key))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "key must match [a-z0-9.-]{1,128}.");
        if (string.IsNullOrWhiteSpace(version) || version.Length > MaxVersionLength || version.Any(char.IsControl))
            return Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"version must be a non-empty query parameter of at most {MaxVersionLength} printable characters.");
        var (declarations, filtersError) = LayerFilterDeclarations.Parse(filters);
        if (declarations == null)
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: filtersError);
        if (!IsGeoJsonSeq(Request.ContentType))
            return Problem(statusCode: StatusCodes.Status415UnsupportedMediaType,
                detail: $"Content-Type must be {GeoJsonSeqMediaType} (UTF-8).");
        if (Request.ContentLength > spool.MaxBodyBytes)
            return BodyTooLarge();
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = spool.MaxBodyBytes;

        string path;
        try
        {
            (path, var length) = await spool.WriteAsync(Request.Body, cancellationToken);
            if (length == 0)
            {
                spool.Delete(path);
                return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "The request body is empty.");
            }
        }
        catch (Exception ex) when (ex is BodyTooLargeException ||
                                   ex is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            return BodyTooLarge();
        }
        var status = await ingest.IngestAsync(key, version, path, declarations, cancellationToken);
        return AcceptedAtAction(nameof(Get), new { key }, status);
    }

    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return BadRequest("key must match [a-z0-9.-]{1,128}.");
        var status = await store.GetAsync(key, cancellationToken);
        return status == null ? NotFound() : Ok(status);
    }

    [HttpDelete("{key}")]
    public async Task<IActionResult> Delete(string key, CancellationToken cancellationToken)
    {
        if (!IsAuthorized())
            return Unauthorized();
        if (!LayerKey.IsValid(key))
            return BadRequest("key must match [a-z0-9.-]{1,128}.");
        await ingest.DeleteAsync(key, cancellationToken);
        return NoContent();
    }

    // ASP.NET Core has no default problem type and title for 413.
    private IActionResult BodyTooLarge() => Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
        title: "Content Too Large", type: "https://tools.ietf.org/html/rfc9110#section-15.5.14",
        detail: $"The request body exceeds {spool.MaxBodyBytes} bytes.");

    private static bool IsGeoJsonSeq(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var mediaType) &&
        mediaType.MediaType.Equals(GeoJsonSeqMediaType, StringComparison.OrdinalIgnoreCase) &&
        (!mediaType.Charset.HasValue || mediaType.Charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase));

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
