// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// Caps the tile renders running in the database at once. The work is in the database, so the cap does not follow
/// this process's CPU count; it stays below the connection pool so that status reads and ingest always find a
/// connection.
/// </summary>
public sealed class RenderGate
{
    private readonly SemaphoreSlim _slots;
    private long _renders;
    private int _active;
    private int _peak;

    public RenderGate(int concurrency, int maxPoolSize)
    {
        Concurrency = Math.Clamp(concurrency, 1, Math.Max(1, maxPoolSize - LayerOptions.ReservedConnections));
        _slots = new SemaphoreSlim(Concurrency);
    }

    public int Concurrency { get; }

    /// <summary>Renders that held a slot since start.</summary>
    public long Renders => Interlocked.Read(ref _renders);

    /// <summary>Renders holding a slot right now, and the most that did at once.</summary>
    public (int Active, int Peak) Load => (Volatile.Read(ref _active), Volatile.Read(ref _peak));

    /// <summary>Waits for a slot; disposing the result frees it.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);
        var active = Interlocked.Increment(ref _active);
        int peak;
        while (active > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, active, peak) != peak) { }
        Interlocked.Increment(ref _renders);
        return new Slot(this);
    }

    private sealed class Slot(RenderGate gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            Interlocked.Decrement(ref gate._active);
            gate._slots.Release();
        }
    }
}
