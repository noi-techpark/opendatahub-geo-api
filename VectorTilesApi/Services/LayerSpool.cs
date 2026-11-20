// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Services;

public sealed class BodyTooLargeException(long limit) : Exception($"Request body exceeds {limit} bytes.")
{
    public long Limit { get; } = limit;
}

/// <summary>Owns the directory where ingest request bodies are written to disk before the background load.</summary>
public class LayerSpool
{
    public const long DefaultMaxBodyBytes = 2L * 1024 * 1024 * 1024;
    private const int BufferSize = 81920;

    public string SpoolDirectory { get; }
    public long MaxBodyBytes { get; }

    private readonly ILogger<LayerSpool> _logger;

    public LayerSpool(IConfiguration configuration, ILogger<LayerSpool> logger)
    {
        _logger = logger;
        SpoolDirectory = configuration["GEO_INGEST_SPOOL_DIR"] is { Length: > 0 } directory
            ? directory
            : Path.Combine(Path.GetTempPath(), "geo-api-ingest");
        MaxBodyBytes = configuration["GEO_INGEST_MAX_BODY_BYTES"] is { Length: > 0 } limit
            ? long.Parse(limit, System.Globalization.CultureInfo.InvariantCulture)
            : DefaultMaxBodyBytes;
        if (MaxBodyBytes <= 0)
            throw new InvalidOperationException("GEO_INGEST_MAX_BODY_BYTES must be positive.");
    }

    /// <summary>Removes spool files left behind by a previous process; their loads were marked failed at startup.</summary>
    public void Reset()
    {
        Directory.CreateDirectory(SpoolDirectory);
        foreach (var file in Directory.EnumerateFiles(SpoolDirectory, "*.geojsonseq"))
            Delete(file);
    }

    /// <summary>Copies the body to a new spool file in fixed-size chunks and returns its path and length.</summary>
    /// <exception cref="BodyTooLargeException">The body is longer than <see cref="MaxBodyBytes"/>.</exception>
    public async Task<(string Path, long Length)> WriteAsync(Stream body, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(SpoolDirectory);
        var path = Path.Combine(SpoolDirectory, Guid.NewGuid().ToString("N") + ".geojsonseq");
        try
        {
            long length = 0;
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    length += read;
                    if (length > MaxBodyBytes)
                        throw new BodyTooLargeException(MaxBodyBytes);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            return (path, length);
        }
        catch
        {
            Delete(path);
            throw;
        }
    }

    public virtual Stream Open(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete ingest spool file {Path}", path);
        }
    }
}
