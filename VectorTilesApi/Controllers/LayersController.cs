// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.OpenApi;
using OpenDataHubVectorTileApi.Services.Layers;

namespace OpenDataHubVectorTileApi.Controllers;

[ApiController]
[Route("api/layers")]
public class LayersController(LayerRepository layers, LayerIngestService ingest, LayerSpool spool) : ControllerBase
{
    public const string GeoJsonSeqMediaType = "application/geo+json-seq";
    private const int MaxVersionLength = 256;

    /// <summary>
    /// Spools the GeoJSONSeq body to disk and loads it in the background. While this instance holds as many loads as
    /// it may, the request waits before its body is read.
    /// </summary>
    [HttpPost("{key}")]
    [RequireIngestToken]
    [StreamedRequestBody(GeoJsonSeqMediaType, "version")]
    [ProducesResponseType<LayerStatus>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> Post(string key, [FromQuery] string? version, [FromQuery] string? filters,
        CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: LayerKey.Rule);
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

        var admission = await ingest.AdmitAsync(cancellationToken);
        string path;
        try
        {
            (path, var length) = await spool.WriteAsync(Request.Body, cancellationToken);
            if (length == 0)
            {
                spool.Delete(path);
                admission.Dispose();
                return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "The request body is empty.");
            }
        }
        catch (Exception ex)
        {
            admission.Dispose();
            if (ex is BodyTooLargeException or BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
                return BodyTooLarge();
            throw;
        }
        var status = await ingest.IngestAsync(admission, key, version, path, declarations, cancellationToken);
        return AcceptedAtAction(nameof(Get), new { key }, status);
    }

    /// <summary>The key of every layer this instance's database holds, once each, in ascending order.</summary>
    [HttpGet]
    [RequireIngestToken]
    [ProducesResponseType<LayerKeys>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized, "application/problem+json")]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(new LayerKeys(await layers.KeysAsync(cancellationToken)));

    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: LayerKey.Rule);
        var status = await layers.GetAsync(key, cancellationToken);
        return status == null ? NotFound() : Ok(status);
    }

    [HttpDelete("{key}")]
    [RequireIngestToken]
    public async Task<IActionResult> Delete(string key, CancellationToken cancellationToken)
    {
        if (!LayerKey.IsValid(key))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: LayerKey.Rule);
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
}
