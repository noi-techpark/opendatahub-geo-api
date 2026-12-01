// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Threading.Channels;
using OpenDataHubVectorTileApi.Models;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// Runs the loads of this instance in the background. Loads are bounded twice: an ingest is admitted before its body
/// is read, at most <see cref="LayerOptions.MaxLoads"/> plus <see cref="LayerOptions.MaxQueued"/> at once, and at
/// most <see cref="LayerOptions.MaxLoads"/> of them write to the database at once. Several instances may share one
/// database: each renews its own loads, and only loads that nobody renewed are cleaned.
/// </summary>
public sealed class LayerIngestService(LayerRepository repository, LayerSpool spool, LayerOptions options,
    ILogger<LayerIngestService> logger) : BackgroundService
{
    // A feature batch is one INSERT; the byte bound keeps a batch of large geometries from growing one statement.
    private const int BatchFeatures = 256;
    private const int BatchBytes = 1024 * 1024;
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    // Cancellation has no timer, so it is never disposed: a superseding request may cancel it after the load ended.
    private sealed record Load(string Key, string Version, string SpoolPath, IReadOnlyList<LayerFilterDeclaration> Filters,
        Guid Id, CancellationTokenSource Cancellation, Admission Admission);

    private readonly SemaphoreSlim _admissions = new(options.MaxLoads + options.MaxQueued);
    private readonly SemaphoreSlim _running = new(options.MaxLoads);
    private readonly Channel<Load> _queue = Channel.CreateUnbounded<Load>(new UnboundedChannelOptions { SingleReader = true });
    // The loads of this instance by key, and whether it accepts more; held only for in-memory changes, never across
    // a database call.
    private readonly Dictionary<string, Load> _active = new();
    private bool _accepting = true;

    // Orders the begin and delete of one key on this instance, so the later request is the one that stays active;
    // different keys rarely share a stripe and never wait on each other's load.
    private readonly SemaphoreSlim[] _keyOrder = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private int _waiting;

    /// <summary>Ingests waiting to be admitted.</summary>
    public int WaitingForAdmission => Volatile.Read(ref _waiting);

    /// <summary>A place among the loads of this instance, held from before the body is read until the load ends.</summary>
    public sealed class Admission : IDisposable
    {
        private SemaphoreSlim? _admissions;

        internal Admission(SemaphoreSlim admissions) => _admissions = admissions;

        public void Dispose() => Interlocked.Exchange(ref _admissions, null)?.Release();
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.IngestEnabled)
            spool.Claim();
        await base.StartAsync(cancellationToken);
    }

    /// <summary>Waits until this instance can take one more load.</summary>
    public async Task<Admission> AdmitAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await _admissions.WaitAsync(cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
        return new Admission(_admissions);
    }

    /// <summary>
    /// Records the load and queues it. Takes ownership of the admission and of the spool file: both are released after
    /// the load, or here if the load is never queued.
    /// </summary>
    public async Task<LayerStatus> IngestAsync(Admission admission, string key, string version, string spoolPath,
        IReadOnlyList<LayerFilterDeclaration> filters, CancellationToken cancellationToken)
    {
        var order = KeyOrder(key);
        try
        {
            await order.WaitAsync(cancellationToken);
        }
        catch
        {
            Release(admission, spoolPath);
            throw;
        }
        try
        {
            var load = new Load(key, version, spoolPath, filters, Guid.NewGuid(), new CancellationTokenSource(), admission);
            try
            {
                lock (_active)
                    if (!_accepting)
                        throw new InvalidOperationException("Layer ingest is shutting down.");
                var status = await repository.BeginAsync(key, version, load.Id, filters, cancellationToken);
                Load? previous = null;
                var queued = false;
                lock (_active)
                {
                    if (_accepting)
                    {
                        _active.Remove(key, out previous);
                        _active[key] = load;
                        queued = _queue.Writer.TryWrite(load);
                    }
                }
                // A load of the same key on another instance notices at its next batch that it was superseded.
                previous?.Cancellation.Cancel();
                if (queued)
                    return status;
                await repository.FailAsync(key, load.Id, "Layer ingest is shutting down.", CancellationToken.None);
                throw new InvalidOperationException("Layer ingest is shutting down.");
            }
            catch
            {
                Release(admission, spoolPath);
                throw;
            }
        }
        finally
        {
            order.Release();
        }
    }

    private SemaphoreSlim KeyOrder(string key) =>
        _keyOrder[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_keyOrder.Length)];

    private void Release(Admission admission, string spoolPath)
    {
        spool.Delete(spoolPath);
        admission.Dispose();
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var order = KeyOrder(key);
        await order.WaitAsync(cancellationToken);
        try
        {
            await repository.DeleteAsync(key, cancellationToken);
            Load? load;
            lock (_active)
                _active.Remove(key, out load);
            load?.Cancellation.Cancel();
        }
        finally
        {
            order.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.IngestEnabled)
            return;
        var maintenance = MaintainAsync(stoppingToken);
        var tasks = new List<Task>();
        try
        {
            // Drain queued requests on shutdown too, so they receive failure status and dispose their tokens.
            await foreach (var load in _queue.Reader.ReadAllAsync())
            {
                tasks.RemoveAll(t => t.IsCompleted);
                tasks.Add(RunAsync(load, stoppingToken));
            }
        }
        finally
        {
            await Task.WhenAll(tasks);
            await maintenance;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_active)
        {
            _accepting = false;
            _queue.Writer.TryComplete();
        }
        await base.StopAsync(cancellationToken);
    }

    // Cleans at start what stopped instances left, then renews this instance's loads and cleans periodically, so a
    // load whose instance died, and the features of a load superseded before its instance died, are removed even if
    // no instance restarts.
    private async Task MaintainAsync(CancellationToken stoppingToken)
    {
        await CleanAsync(stoppingToken);
        using var timer = new PeriodicTimer(options.HeartbeatInterval);
        var sinceCleaning = TimeSpan.Zero;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await repository.RenewAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Could not renew the layer loads of this instance");
                }
                sinceCleaning += options.HeartbeatInterval;
                if (sinceCleaning < options.StaleAfter)
                    continue;
                sinceCleaning = TimeSpan.Zero;
                await CleanAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CleanAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var key in await repository.FailStaleLoadsAsync(options.StaleAfter, stoppingToken))
                logger.LogWarning("Layer load of {Key} failed: its instance stopped renewing it", key);
            await repository.DeleteOrphanedFeaturesAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not clean interrupted layer loads");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunAsync(Load load, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(load.Cancellation.Token, stoppingToken);
        var token = cancellation.Token;
        try
        {
            try
            {
                await _running.WaitAsync(token);
            }
            catch
            {
                spool.Delete(load.SpoolPath);
                throw;
            }
            try
            {
                cancellation.CancelAfter(options.LoadTimeout);
                await AppendSpoolAsync(load, token);
                if (!await repository.PublishAsync(load.Key, load.Id, token))
                    throw new OperationCanceledException("Ingest superseded.");
            }
            finally
            {
                _running.Release();
            }
        }
        catch (Exception ex)
        {
            var error = ex switch
            {
                OperationCanceledException => "Ingest cancelled or timed out.",
                InvalidDataException => ex.Message,
                _ => "Layer ingest failed."
            };
            logger.LogWarning(ex, "Layer ingest {Key}/{RequestId} failed: {Error}", load.Key, load.Id, error);
            try
            {
                using var cleanup = new CancellationTokenSource(CleanupTimeout);
                await repository.FailAsync(load.Key, load.Id, error, cleanup.Token);
            }
            catch (Exception cleanupError)
            {
                logger.LogError(cleanupError, "Could not clean up layer ingest {Key}/{RequestId}", load.Key, load.Id);
            }
        }
        finally
        {
            lock (_active)
            {
                if (_active.TryGetValue(load.Key, out var current) && current.Id == load.Id)
                    _active.Remove(load.Key);
            }
            load.Admission.Dispose();
        }
    }

    // The spool is deleted before publish or failure is recorded, so a caller that sees a final status sees no spool.
    private async Task AppendSpoolAsync(Load load, CancellationToken token)
    {
        try
        {
            await using var stream = spool.Open(load.SpoolPath);
            var batch = new List<LayerFeature>(BatchFeatures);
            var batchSize = 0;
            await foreach (var feature in GeoJsonSequenceParser.ReadAsync(stream, options.MaxLineBytes, token))
            {
                if (LayerFilterDeclarations.Check(load.Filters, feature.Layer, feature.Props, options.FilterLimits) is { } problem)
                    throw new InvalidDataException($"Feature {feature.Fid} of layer {feature.Layer}: {problem}.");
                batch.Add(feature);
                batchSize += feature.Geometry.GetRawText().Length + feature.Props.GetRawText().Length;
                if (batch.Count < BatchFeatures && batchSize < BatchBytes)
                    continue;
                if (!await repository.AppendAsync(load.Key, load.Version, load.Id, batch, token))
                    throw new OperationCanceledException("Ingest superseded.");
                batch.Clear();
                batchSize = 0;
            }
            if (batch.Count > 0 && !await repository.AppendAsync(load.Key, load.Version, load.Id, batch, token))
                throw new OperationCanceledException("Ingest superseded.");
        }
        finally
        {
            spool.Delete(load.SpoolPath);
        }
    }
}
