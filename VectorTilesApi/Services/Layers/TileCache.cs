// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Microsoft.Extensions.Caching.Memory;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// Tiles by identity, bounded in bytes, with one render per identity at a time: concurrent misses share it, and it
/// is cancelled when the last of them leaves, so abandoned requests leave no query running.
/// </summary>
public sealed class TileCache : IDisposable
{
    // Counted per entry besides the tile and the key (UTF-16): the bookkeeping of the cache entry itself.
    private const int EntryOverheadBytes = 256;

    private readonly MemoryCache _cache;
    private readonly TimeSpan _ttl;
    private readonly Dictionary<string, InFlightRender> _rendering = [];

    private sealed class InFlightRender
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task<byte[]> Task { get; set; } = System.Threading.Tasks.Task.FromResult<byte[]>([]);
        public int Waiters { get; set; }
        public bool Abandoned { get; set; }
    }

    public TileCache(TimeSpan ttl, long maxBytes)
    {
        _ttl = ttl;
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = maxBytes, TrackStatistics = true });
    }

    /// <summary>Renders that callers are still waiting for.</summary>
    public int InFlightRenders
    {
        get { lock (_rendering) return _rendering.Count; }
    }

    /// <summary>Callers waiting for those renders.</summary>
    public int Waiters
    {
        get { lock (_rendering) return _rendering.Values.Sum(f => f.Waiters); }
    }

    /// <summary>Entries and accounted bytes currently held.</summary>
    public (long Entries, long Bytes) Usage
    {
        get
        {
            var statistics = _cache.GetCurrentStatistics();
            return (statistics?.CurrentEntryCount ?? 0, statistics?.CurrentEstimatedSize ?? 0);
        }
    }

    /// <summary>
    /// The cached tile of <paramref name="identity"/>, or the result of a render shared with every concurrent caller
    /// of the same identity. A zero lifetime switches the cache off and renders every call.
    /// </summary>
    public async Task<byte[]> GetOrRenderAsync(string identity, Func<CancellationToken, Task<byte[]>> render,
        CancellationToken cancellationToken)
    {
        if (_ttl == TimeSpan.Zero)
            return await render(cancellationToken);
        if (_cache.TryGetValue(identity, out byte[]? cached) && cached != null)
            return cached;

        InFlightRender flight;
        lock (_rendering)
        {
            if (!_rendering.TryGetValue(identity, out flight!) || flight.Abandoned)
            {
                flight = new InFlightRender();
                flight.Task = RenderAndCacheAsync(identity, flight, render);
                _rendering[identity] = flight;
            }
            flight.Waiters++;
        }
        try
        {
            return await flight.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            var abandon = false;
            lock (_rendering)
            {
                if (--flight.Waiters == 0 && !flight.Task.IsCompleted)
                    abandon = flight.Abandoned = true;
            }
            // Cancelled outside the lock: the flag already keeps new callers off this render, and Cancel runs callbacks.
            if (abandon)
                flight.Cancellation.Cancel();
        }
    }

    private async Task<byte[]> RenderAndCacheAsync(string identity, InFlightRender flight,
        Func<CancellationToken, Task<byte[]>> render)
    {
        try
        {
            var tile = await Task.Run(() => render(flight.Cancellation.Token));
            _cache.Set(identity, tile, new MemoryCacheEntryOptions
            {
                Size = tile.Length + identity.Length * sizeof(char) + EntryOverheadBytes,
                AbsoluteExpirationRelativeToNow = _ttl
            });
            return tile;
        }
        finally
        {
            lock (_rendering)
            {
                if (_rendering.TryGetValue(identity, out var current) && ReferenceEquals(current, flight))
                    _rendering.Remove(identity);
            }
        }
    }

    public void Dispose() => _cache.Dispose();
}
