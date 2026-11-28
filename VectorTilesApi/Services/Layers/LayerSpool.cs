// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Services.Layers;

public sealed class BodyTooLargeException(long limit) : Exception($"Request body exceeds {limit} bytes.")
{
    public long Limit { get; } = limit;
}

/// <summary>
/// Owns the directory where ingest request bodies are written to disk before the background load. The directory
/// belongs to one instance, which holds a lock file in it while it runs and empties it when it starts.
/// </summary>
public class LayerSpool(LayerOptions options, ILogger<LayerSpool> logger) : IDisposable
{
    private const int BufferSize = 81920;
    public const string LockFile = ".instance.lock";

    private FileStream? _claim;

    public string SpoolDirectory { get; } = options.SpoolDirectory;
    public long MaxBodyBytes { get; } = options.MaxBodyBytes;

    /// <summary>
    /// Takes the directory for this instance and removes spool files left behind by a previous process; their loads
    /// are failed once nobody renews them.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another instance holds the directory.</exception>
    public void Claim()
    {
        Directory.CreateDirectory(SpoolDirectory);
        try
        {
            // FileShare.None is an exclusive lock on the file, so a second instance cannot open it while this one runs.
            _claim ??= new FileStream(Path.Combine(SpoolDirectory, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"GEO_INGEST_SPOOL_DIR {SpoolDirectory} is held by another instance; give every instance its own directory.", ex);
        }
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
            logger.LogWarning(ex, "Could not delete ingest spool file {Path}", path);
        }
    }

    public void Dispose()
    {
        _claim?.Dispose();
        GC.SuppressFinalize(this);
    }
}
